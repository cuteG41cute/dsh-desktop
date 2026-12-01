// dsh-web-search-searxng — SearXNG search provider for DeepSeek Harness
//
// Registers into the web capability seam as provider id `searxng`:
//   ctx.web.registerSearchProvider({ id, available, search })
//
// Config:
//   baseURL    SearXNG base, e.g. https://searxng.example.com:28829
//   username   optional Basic auth user (fallback: $SEARXNG_USERNAME)
//   password   optional Basic auth password (fallback: $SEARXNG_PASSWORD)
//   categories / language  optional SearXNG query params
//   timeoutMs  default 20000
//   id         default "searxng"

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

    async function search(request, signal) {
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
          // 401 通常是没有配置 Basic 认证，403 通常是 SearXNG 的 limiter/JSON 格式未开启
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

    ctx.web.registerSearchProvider({
      id: providerId,
      available: () => base.length > 0,
      search,
    })
  },
}
