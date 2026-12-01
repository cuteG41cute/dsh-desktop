// dsh-web-search-searxng — client half: a settings page on the Plugins screen.
// Talks to the host through its own small JSON API on the webServer route.

window.__ModuleLoader__.load({
  id: 'dsh-web-search-searxng',
  factory: (require) => {
    const react = require('react')
    const inject = ['slots']
    const ROUTE = '/dsh-web-search-searxng/api'

    function rpc(method, args) {
      return fetch(ROUTE, {
        method: 'POST',
        headers: { 'Content-Type': 'application/json' },
        body: JSON.stringify({ method, args: args || {} }),
      }).then((r) => r.json()).catch((e) => ({ ok: false, error: String(e && e.message || e) }))
    }

    const label = (text) => react.createElement('div', {
      style: { fontSize: 11, color: 'var(--dsw-alias-label-secondary, #8a8a8a)', marginBottom: 4 },
    }, text)

    const row = (text, node) => react.createElement('label', {
      style: { display: 'block', marginBottom: 10 },
    }, label(text), node)

    const boxStyle = {
      width: '100%', boxSizing: 'border-box', padding: '6px 8px', fontSize: 12,
      borderRadius: 6, border: '1px solid var(--dsw-alias-divider, rgba(128,128,128,0.35))',
      background: 'var(--dsw-alias-bg-primary, transparent)', color: 'inherit',
    }

    const input = (value, onChange, type) => react.createElement('input', {
      type: type || 'text',
      value: value === undefined || value === null ? '' : String(value),
      onChange: (e) => onChange(e.target.value),
      style: boxStyle,
    })

    const select = (value, options, onChange) => react.createElement('select', {
      value: value || '',
      onChange: (e) => onChange(e.target.value),
      style: boxStyle,
    }, options.map((o) => react.createElement('option', { key: o.id, value: o.id }, o.name || o.id)))

    function Card(props) {
      const [cfg, setCfg] = react.useState(null)
      const [catalog, setCatalog] = react.useState([])
      const [busy, setBusy] = react.useState(false)
      const [msg, setMsg] = react.useState('')

      react.useEffect(() => {
        if (props && props.view === 'summary') return
        rpc('get').then((r) => { if (r.ok) setCfg(r.config); else setMsg(r.error || '读取失败') })
        rpc('catalog').then((r) => { if (r.ok) setCatalog(r.providers || []) })
      }, [])

      if (props && props.view === 'summary') {
        return react.createElement('div', null, '配置 SearXNG 地址、账号、候选数量和 AI 筛选模型。')
      }
      if (!cfg) return react.createElement('div', { style: { padding: 16, fontSize: 12 } }, '加载中…')

      const set = (k) => (v) => setCfg({ ...cfg, [k]: v })
      const providerOptions = catalog.map((p) => ({ id: p.id, name: p.id }))
      const active = catalog.find((p) => p.id === cfg.provider)
      const modelOptions = active ? active.models : []

      const save = () => {
        setBusy(true); setMsg('')
        rpc('save', cfg).then((r) => {
          setBusy(false)
          if (r.ok) { setCfg(r.config); setMsg('已保存') } else { setMsg(r.error || '保存失败') }
        })
      }

      return react.createElement('div', { style: { padding: 16, maxWidth: 620 } }, [
        row('API URL', input(cfg.baseURL, set('baseURL'))),
        row('用户名', input(cfg.username, set('username'))),
        row('密码 / 密钥', input(cfg.password, set('password'), 'password')),
        react.createElement('div', { key: 'g1', style: { display: 'flex', gap: 12 } }, [
          react.createElement('div', { key: 'c', style: { flex: 1 } }, row('网页拉取数', input(cfg.candidates, (v) => set('candidates')(Number(v) || 0), 'number'))),
          react.createElement('div', { key: 'k', style: { flex: 1 } }, row('网页筛选数', input(cfg.keep, (v) => set('keep')(Number(v) || 0), 'number'))),
        ]),
        react.createElement('label', { key: 'r', style: { display: 'flex', alignItems: 'center', gap: 8, marginBottom: 10, fontSize: 12 } }, [
          react.createElement('input', { key: 'cb', type: 'checkbox', checked: cfg.rerank === true, onChange: (e) => setCfg({ ...cfg, rerank: e.target.checked }) }),
          react.createElement('span', { key: 't' }, '启用 AI 筛选'),
        ]),
        row('搜索超时（秒）', input(Math.round((cfg.timeoutMs || 20000) / 1000), (v) => setCfg({ ...cfg, timeoutMs: Math.max(1, Number(v) || 1) * 1000 }), 'number')),
        react.createElement('label', { key: 'fb', style: { display: 'flex', alignItems: 'center', gap: 8, marginBottom: 10, fontSize: 12 } }, [
          react.createElement('input', { key: 'cb', type: 'checkbox', checked: cfg.fallback !== false, onChange: (e) => setCfg({ ...cfg, fallback: e.target.checked }) }),
          react.createElement('span', { key: 't' }, 'SearXNG 不通时自动回退 DeepSeek'),
        ]),
        react.createElement('div', { key: 'g3', style: { display: 'flex', gap: 12, alignItems: 'flex-end', marginBottom: 10 } }, [
          react.createElement('label', { key: 'f', style: { display: 'flex', alignItems: 'center', gap: 8, fontSize: 12 } }, [
            react.createElement('input', { key: 'cb', type: 'checkbox', checked: cfg.fetchEnabled !== false, onChange: (e) => setCfg({ ...cfg, fetchEnabled: e.target.checked }) }),
            react.createElement('span', { key: 't' }, '用 SearXNG 抓取网页（web_fetch）'),
          ]),
          react.createElement('div', { key: 'm', style: { width: 190 } }, row('抓取字符上限', input(cfg.fetchMaxChars, (v) => set('fetchMaxChars')(Number(v) || 0), 'number'))),
        ]),
        react.createElement('div', { key: 'g2', style: { display: 'flex', gap: 12 } }, [
          react.createElement('div', { key: 'p', style: { flex: 1 } }, row('筛选模型 provider',
            providerOptions.length
              ? select(cfg.provider, providerOptions, (v) => setCfg({ ...cfg, provider: v }))
              : input(cfg.provider, set('provider')))),
          react.createElement('div', { key: 'm', style: { flex: 1 } }, row('筛选模型',
            modelOptions.length
              ? select(cfg.model, modelOptions, (v) => setCfg({ ...cfg, model: v }))
              : input(cfg.model, set('model')))),
        ]),
        react.createElement('div', { key: 'f', style: { display: 'flex', alignItems: 'center', gap: 10, marginTop: 4 } }, [
          react.createElement('button', {
            key: 'b', onClick: save, disabled: busy,
            style: { padding: '6px 14px', fontSize: 12, borderRadius: 6, border: '1px solid transparent', cursor: busy ? 'default' : 'pointer' },
          }, busy ? '保存中…' : '保存'),
          react.createElement('span', { key: 'm', style: { fontSize: 11, color: 'var(--dsw-alias-label-secondary, #8a8a8a)' } }, msg),
        ]),
      ])
    }

    function apply(ctx) {
      const slots = ctx.get('slots')
      if (!slots) return
      slots.inject('plugins.item', () => slots.register({
        name: 'plugins.item',
        id: 'web-search-searxng',
        order: 30,
        label: () => 'SearXNG 搜索',
      }, (props) => Card(props)))
    }

    return { apply, inject }
  },
})
