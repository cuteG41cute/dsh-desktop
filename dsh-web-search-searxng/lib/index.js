// dsh-web-search-searxng — SearXNG search provider for DeepSeek Harness
//
// Registers into the web capability seam as provider id `searxng`
// (ctx.web.registerSearchProvider) and exposes a small config API used by the
// plugin's own settings page on the Plugins screen:
//   POST /dsh-web-search-searxng/api { method: 'get' | 'save', args }
//
// Config is persisted at $DSH_HOME/web-search-searxng.json so the page can edit
// it without touching cordis.patch.yml. Search may rerank candidates through
// ctx.llm; any model failure falls back to SearXNG's own order.

import { readFileSync, writeFileSync, mkdirSync } from 'node:fs'
import { join, dirname } from 'node:path'

const DEFAULT_ID = 'searxng'
const ROUTE = '/dsh-web-search-searxng/api'

function configPath() {
  const home = process.env.DSH_HOME || join(process.env.USERPROFILE || process.env.HOME || '.', '.dsh')
  return join(home, 'web-search-searxng.json')
}

export default {
  name: 'web-search-searxng',
  inject: ['web', 'webServer'],

  apply(ctx, config = {}) {
    const defaults = {
      baseURL: config.baseURL || '',
      username: config.username || process.env.SEARXNG_USERNAME || '',
      password: config.password || process.env.SEARXNG_PASSWORD || '',
      candidates: Number(config.rerank?.candidates || 30),
      keep: Number(config.rerank?.keep || 10),
      rerank: config.rerank?.enabled === true,
      provider: String(config.rerank?.provider || 'deepseek-official'),
      model: String(config.rerank?.model || 'deepseek-v4-flash'),
      timeoutMs: Number(config.timeoutMs || 20000),
      rerankTimeoutMs: Number(config.rerank?.timeoutMs || 10000),
      id: config.id || DEFAULT_ID,
      fetchId: config.fetchId || 'searxng-fetch',
      fetchEnabled: config.fetchEnabled !== false,
      fetchMaxChars: Number(config.fetchMaxChars || 4000),
      fallback: config.fallback !== false,
      fallbackSearch: String(config.fallbackSearch || 'deepseek-search-api'),
      fallbackFetch: String(config.fallbackFetch || 'deepseek-fetch-api'),
    }

    let cfg = { ...defaults }
    try {
      const disk = JSON.parse(readFileSync(configPath(), 'utf8').replace(/^\uFEFF/, ''))
      cfg = { ...cfg, ...disk }
    } catch { }

    function persist() {
      try {
        const p = configPath()
        mkdirSync(dirname(p), { recursive: true })
        writeFileSync(p, JSON.stringify(cfg, null, 2) + '\n', 'utf8')
      } catch { }
    }

    function view() {
      return {
        baseURL: cfg.baseURL, username: cfg.username, password: cfg.password,
        candidates: cfg.candidates, keep: cfg.keep, rerank: cfg.rerank,
        provider: cfg.provider, model: cfg.model,
        fetchEnabled: cfg.fetchEnabled, fetchMaxChars: cfg.fetchMaxChars, fallback: cfg.fallback, timeoutMs: cfg.timeoutMs,
      }
    }

    /** 去掉孤立代理项/控制字符：这些会让上游的工具输出校验（lossless JSON）失败 */
    function cleanStr(s) {
      s = String(s == null ? '' : s)
      var out = ''
      for (var i = 0; i < s.length; i++) {
        var c = s.charCodeAt(i)
        if (c >= 0xD800 && c <= 0xDBFF) {
          var n = i + 1 < s.length ? s.charCodeAt(i + 1) : 0
          if (n >= 0xDC00 && n <= 0xDFFF) { out += s[i] + s[i + 1]; i++ } else out += '\uFFFD'
        } else if (c >= 0xDC00 && c <= 0xDFFF) out += '\uFFFD'
        else if (c < 0x20 && c !== 9 && c !== 10) out += ' '
        else out += s[i]
      }
      return out
    }
    async function fetchSearxng(request, signal) {
      const base = String(cfg.baseURL || '').trim().replace(/\/+$/, '')
      if (!base) throw new Error('searxng: baseURL is not configured')

      const params = new URLSearchParams()
      params.set('q', String(request?.query ?? ''))
      params.set('format', 'json')

      const ac = new AbortController()
      const onAbort = () => { try { ac.abort(signal.reason) } catch { } }
      if (signal) signal.addEventListener('abort', onAbort, { once: true })
      const timer = setTimeout(() => { try { ac.abort(new Error('searxng timeout')) } catch { } }, cfg.timeoutMs)

      try {
        const headers = { accept: 'application/json' }
        if (cfg.username) headers.authorization = 'Basic ' + Buffer.from(cfg.username + ':' + cfg.password).toString('base64')
        const res = await fetch(base + '/search?' + params.toString(), { headers, signal: ac.signal })
        const text = await res.text()
        if (!res.ok) throw new Error(`searxng HTTP ${res.status}: ${text.slice(0, 160)}`)
        let data
        try { data = JSON.parse(text) } catch { throw new Error('searxng did not return JSON (enable json in search.formats)') }
        const items = Array.isArray(data.results) ? data.results : []
        const sources = items.map((r) => ({
          title: cleanStr(r.title || r.url || ''),
          url: cleanStr(r.url || ''),
          snippet: cleanStr(r.content || ''),
        })).filter((s) => s.url.length > 0)
        return { sources, truncated: false }
      } finally {
        clearTimeout(timer)
        if (signal) signal.removeEventListener('abort', onAbort)
      }
    }

    function buildPrompt(query, sources) {
      const lines = sources.map((s, i) => `[${i}] ${s.title}\n    ${s.url}\n    ${(s.snippet || '').replace(/\s+/g, ' ').slice(0, 220)}`)
      return ['你是搜索结果重排器。下面是用户查询和候选网页列表。',
        '请从中挑选与查询最相关、最可信的网页，按相关度从高到低排列。',
        `最多返回 ${cfg.keep} 个，只返回 JSON 数组，例如 [3,0,7]，不要任何解释。`,
        '', `查询：${query}`, '', ...lines].join('\n')
    }

    async function askModel(prompt) {
      const llm = typeof ctx.get === 'function' ? ctx.get('llm') : undefined
      if (!llm || typeof llm.stream !== 'function') throw new Error('llm service unavailable')
      const ac = new AbortController()
      const timer = setTimeout(() => { try { ac.abort(new Error('rerank timeout')) } catch { } }, cfg.rerankTimeoutMs)
      try {
        let text = ''
        // dsh 0.3.0 契约：llm.stream(options) 为单参数，取消信号必须放 options.signal
        // （第二个参数会被忽略，rerank 超时防护将失效）
        const stream = llm.stream({
          provider: cfg.provider,
          model: cfg.model,
          messages: [{ role: 'user', content: [{ type: 'text', text: prompt }] }],
          signal: ac.signal,
        })
        for await (const chunk of stream) {
          if (chunk?.type === 'text-delta' && typeof chunk.text === 'string') text += chunk.text
          else if (chunk?.type === 'text' && typeof chunk.text === 'string') text += chunk.text
        }
        return text
      } finally { clearTimeout(timer) }
    }

    function parseOrder(text, count) {
      const m = String(text || '').match(/\[[\s\S]*?\]/)
      if (!m) return null
      try {
        const arr = JSON.parse(m[0])
        if (!Array.isArray(arr)) return null
        const seen = new Set(); const out = []
        for (const v of arr) {
          const i = Number(v)
          if (Number.isInteger(i) && i >= 0 && i < count && !seen.has(i)) { seen.add(i); out.push(i) }
        }
        return out.length ? out : null
      } catch { return null }
    }

    async function searchViaSearxng(request, signal) {
      const result = await fetchSearxng(request, signal)
      if (!cfg.rerank || result.sources.length <= cfg.keep) return result
      const candidates = result.sources.slice(0, Math.max(cfg.keep, cfg.candidates))
      try {
        const text = await askModel(buildPrompt(String(request?.query ?? ''), candidates))
        const order = parseOrder(text, candidates.length)
        if (!order) return { ...result, sources: candidates.slice(0, cfg.keep) }
        const picked = order.slice(0, cfg.keep).map((i) => candidates[i])
        try { console.log(`[dsh-web-search-searxng] rerank ${candidates.length} -> ${picked.length}`) } catch { }
        return { ...result, sources: picked }
      } catch {
        try { console.log('[dsh-web-search-searxng] rerank failed, fallback to searxng order') } catch { }
        return { ...result, sources: candidates.slice(0, cfg.keep) }
      }
    }

    async function fetchViaSearxng(request, signal) {
      const base = String(cfg.baseURL || '').trim().replace(/\/+$/, '')
      if (!base) throw new Error('searxng: baseURL is not configured')
      const target = String(request?.url || '')
      if (!target) throw new Error('searxng fetch: url is required')
      const ac = new AbortController()
      const onAbort = () => { try { ac.abort(signal.reason) } catch { } }
      if (signal) signal.addEventListener('abort', onAbort, { once: true })
      const timer = setTimeout(() => { try { ac.abort(new Error('searxng fetch timeout')) } catch { } }, cfg.timeoutMs)
      try {
        const headers = { accept: 'application/json' }
        if (cfg.username) headers.authorization = 'Basic ' + Buffer.from(cfg.username + ':' + cfg.password).toString('base64')
        const url = base + '/fetch?url=' + encodeURIComponent(target) + '&max_chars=' + encodeURIComponent(String(cfg.fetchMaxChars || 4000))
        const res = await fetch(url, { headers, signal: ac.signal })
        const text = await res.text()
        if (!res.ok) throw new Error(`searxng fetch HTTP ${res.status}: ${text.slice(0, 160)}`)
        let data
        try { data = JSON.parse(text) } catch { throw new Error('searxng fetch did not return JSON') }
        const ct = String(data.content_type || '')
        const kind = ct.includes('html') ? 'html' : 'text'
        return {
          url: String(data.final_url || data.url || target),
          statusCode: Number(data.status || 200),
          body: { kind, content: String(data.text || '') },
          truncated: data.truncated === true,
        }
      } finally {
        clearTimeout(timer)
        if (signal) signal.removeEventListener('abort', onAbort)
      }
    }

    function providerMap(name) {
      const svc = ctx.web
      return name === 'search' ? svc.searchProviders : svc.fetchProviders
    }

    async function search(request, signal) {
      try {
        return await searchViaSearxng(request, signal)
      } catch (err) {
        if (!cfg.fallback) throw err
        const map = providerMap('search')
        const fb = map && typeof map.get === 'function' ? map.get(cfg.fallbackSearch) : undefined
        if (!fb || (typeof fb.available === 'function' && !fb.available())) throw err
        try {
          console.log(`[dsh-web-search-searxng] searxng failed (${String(err?.message || err)}), fallback to ${cfg.fallbackSearch}`)
        } catch { }
        return fb.search(request, signal)
      }
    }

    async function fetchWithFallback(request, signal) {
      try {
        return await fetchViaSearxng(request, signal)
      } catch (err) {
        if (!cfg.fallback) throw err
        const map = providerMap('fetch')
        const fb = map && typeof map.get === 'function' ? map.get(cfg.fallbackFetch) : undefined
        if (!fb || (typeof fb.available === 'function' && !fb.available())) throw err
        try {
          console.log(`[dsh-web-search-searxng] searxng fetch failed (${String(err?.message || err)}), fallback to ${cfg.fallbackFetch}`)
        } catch { }
        return fb.fetch(request, signal)
      }
    }

    ctx.web.registerSearchProvider({ id: cfg.id, available: () => String(cfg.baseURL || '').trim().length > 0, search })
    if (cfg.fetchEnabled) {
      ctx.web.registerFetchProvider({ id: cfg.fetchId, available: () => String(cfg.baseURL || '').trim().length > 0, fetch: fetchWithFallback })
    }

    ctx.effect(() => ctx.webServer.register({
      kind: 'exact',
      path: ROUTE,
      handler: async (req, res) => {
        try {
          if (req.method !== 'POST') { res.writeHead(405); res.end(); return }
          let body = ''
          for await (const chunk of req) body += chunk
          const payload = JSON.parse(body || '{}')
          if (payload.method === 'get') {
            res.writeHead(200, { 'content-type': 'application/json' })
            res.end(JSON.stringify({ ok: true, config: view() }))
            return
          }
          if (payload.method === 'catalog') {
            const llm = typeof ctx.get === 'function' ? ctx.get('llm') : undefined
            const providers = []
            try {
              for (const p of (llm?.listProviders?.() || [])) {
                const id = p.id || p.provider || p.name
                if (!id) continue
                let models = []
                try {
                  models = (await llm.listModels(id)) || []
                } catch { }
                providers.push({ id, models: models.map((m) => ({ id: m.id, name: m.name || m.id })) })
              }
            } catch { }
            res.writeHead(200, { 'content-type': 'application/json' })
            res.end(JSON.stringify({ ok: true, providers }))
            return
          }
          if (payload.method === 'save') {
            const a = payload.args || {}
            for (const k of ['baseURL', 'username', 'password', 'provider', 'model']) {
              if (typeof a[k] === 'string') cfg[k] = a[k]
            }
            if (Number.isFinite(Number(a.candidates))) cfg.candidates = Number(a.candidates)
            if (Number.isFinite(Number(a.keep))) cfg.keep = Number(a.keep)
            if (typeof a.rerank === 'boolean') cfg.rerank = a.rerank
            if (typeof a.fetchEnabled === 'boolean') cfg.fetchEnabled = a.fetchEnabled
            if (Number.isFinite(Number(a.fetchMaxChars))) cfg.fetchMaxChars = Number(a.fetchMaxChars)
            if (typeof a.fallback === 'boolean') cfg.fallback = a.fallback
            if (Number.isFinite(Number(a.timeoutMs))) cfg.timeoutMs = Number(a.timeoutMs)
            persist()
            res.writeHead(200, { 'content-type': 'application/json' })
            res.end(JSON.stringify({ ok: true, config: view() }))
            return
          }
          res.writeHead(400, { 'content-type': 'application/json' })
          res.end(JSON.stringify({ ok: false, error: 'unknown method' }))
        } catch (e) {
          res.writeHead(500, { 'content-type': 'application/json' })
          res.end(JSON.stringify({ ok: false, error: String(e?.message || e) }))
        }
      },
    }))
  },
}
