// dsh-web-search-searxng — SearXNG search provider for DeepSeek Harness
//
// Registers into the web capability seam as provider id `searxng`:
//   ctx.web.registerSearchProvider({ id, available, search })
//
// Optional two-stage flow:
//   1. fetch `candidates` results from SearXNG (default 30)
//   2. ask the harness model (ctx.llm) to pick/order the most relevant ones
//   3. return up to `keep` sources (default 10); on any model failure fall back
//      to SearXNG's own order, so search never breaks because of reranking.

const DEFAULT_ID = 'searxng'
const DEFAULT_TIMEOUT = 20000

export default {
  name: 'web-search-searxng',
  inject: ['web'],

  apply(ctx, config = {}) {
    const base = String(config.baseURL || '').trim().replace(/\/+$/, '')
    const username = config.username || process.env.SEARXNG_USERNAME || ''
    const password = config.password || process.env.SEARXNG_PASSWORD || ''
    const timeoutMs = Number(config.timeoutMs || DEFAULT_TIMEOUT)
    const providerId = config.id || DEFAULT_ID

    const rerank = {
      enabled: config.rerank?.enabled === true,
      candidates: Number(config.rerank?.candidates || 30),
      keep: Number(config.rerank?.keep || 10),
      provider: String(config.rerank?.provider || 'deepseek-official'),
      model: String(config.rerank?.model || 'deepseek-v4-flash'),
      timeoutMs: Number(config.rerank?.timeoutMs || 10000),
    }

    async function fetchSearxng(request, signal) {
      if (!base) throw new Error('searxng: baseURL is not configured')

      const params = new URLSearchParams()
      params.set('q', String(request?.query ?? ''))
      params.set('format', 'json')
      if (config.categories) params.set('categories', String(config.categories))
      if (config.language) params.set('language', String(config.language))

      const ac = new AbortController()
      const onAbort = () => { try { ac.abort(signal.reason) } catch { } }
      if (signal) signal.addEventListener('abort', onAbort, { once: true })
      const timer = setTimeout(() => { try { ac.abort(new Error('searxng timeout')) } catch { } }, timeoutMs)

      try {
        const headers = { accept: 'application/json' }
        if (username) headers.authorization = 'Basic ' + Buffer.from(username + ':' + password).toString('base64')

        const res = await fetch(base + '/search?' + params.toString(), { headers, signal: ac.signal })
        const text = await res.text()
        if (!res.ok) {
          throw new Error(`searxng HTTP ${res.status}: ${text.slice(0, 160)}`)
        }
        let data
        try { data = JSON.parse(text) } catch {
          throw new Error('searxng did not return JSON (enable json in search.formats)')
        }

        const items = Array.isArray(data.results) ? data.results : []
        const sources = items
          .map((r) => ({
            title: String(r.title || r.url || ''),
            url: String(r.url || ''),
            snippet: String(r.content || ''),
            ...(r.publishedDate ? { publishedAt: String(r.publishedDate) } : {}),
          }))
          .filter((s) => s.url.length > 0)

        const answer = Array.isArray(data.answers) && data.answers.length > 0
          ? String(data.answers[0]?.answer || '')
          : undefined
        return answer ? { sources, answer } : { sources }
      } finally {
        clearTimeout(timer)
        if (signal) signal.removeEventListener('abort', onAbort)
      }
    }

    function buildPrompt(query, sources) {
      const lines = sources.map((s, i) => {
        const snippet = (s.snippet || '').replace(/\s+/g, ' ').slice(0, 220)
        return `[${i}] ${s.title}\n    ${s.url}\n    ${snippet}`
      })
      return [
        '你是搜索结果重排器。下面是用户查询和候选网页列表。',
        '请从中挑选与查询最相关、最可信的网页，按相关度从高到低排列。',
        `最多返回 ${rerank.keep} 个，只返回 JSON 数组，例如 [3,0,7]，不要任何解释。`,
        '',
        `查询：${query}`,
        '',
        ...lines,
      ].join('\n')
    }

    async function askModel(prompt) {
      const llm = typeof ctx.get === 'function' ? ctx.get('llm') : undefined
      if (!llm || typeof llm.stream !== 'function') throw new Error('llm service unavailable')
      const ac = new AbortController()
      const timer = setTimeout(() => { try { ac.abort(new Error('rerank timeout')) } catch { } }, rerank.timeoutMs)
      try {
        let text = ''
        const stream = llm.stream({
          provider: rerank.provider,
          model: rerank.model,
          messages: [{ role: 'user', content: [{ type: 'text', text: prompt }] }],
        }, ac.signal)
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
        const seen = new Set()
        const out = []
        for (const v of arr) {
          const i = Number(v)
          if (Number.isInteger(i) && i >= 0 && i < count && !seen.has(i)) { seen.add(i); out.push(i) }
        }
        return out.length ? out : null
      } catch { return null }
    }

    async function search(request, signal) {
      const result = await fetchSearxng(request, signal)
      if (!rerank.enabled || result.sources.length <= rerank.keep) return result

      const candidates = result.sources.slice(0, Math.max(rerank.keep, rerank.candidates))
      try {
        const text = await askModel(buildPrompt(String(request?.query ?? ''), candidates))
        const order = parseOrder(text, candidates.length)
        if (!order) return { ...result, sources: candidates.slice(0, rerank.keep) }
        const picked = order.slice(0, rerank.keep).map((i) => candidates[i])
        try { console.log(`[dsh-web-search-searxng] rerank ${candidates.length} -> ${picked.length}`) } catch { }
        return { ...result, sources: picked }
      } catch {
        // 重排失败（无 key/超时/模型不认）就退回 SearXNG 原始顺序，保证搜索可用
        try { console.log('[dsh-web-search-searxng] rerank failed, fallback to searxng order') } catch { }
        return { ...result, sources: candidates.slice(0, rerank.keep) }
      }
    }

    ctx.web.registerSearchProvider({
      id: providerId,
      available: () => base.length > 0,
      search,
    })
  },
}
