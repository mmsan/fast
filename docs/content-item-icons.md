# Dynamic content icons

Each `f.registerItems({sourceId, items})` item may provide an optional `icon`:

```js
f.registerItems({sourceId: 'articles', items: [
  {id: 'post-1', name: 'A post', target: 'caller-owned-target',
    actions: ['open', 'edit'], icon: 'markdown'},
]})
```

Supported case-sensitive names are `js`, `markdown`, `text`, `file`, `directory`,
`link`, `code`, `python`, `image`, `video`, `audioFile`, `zip`, `word`, `excel`,
and `ppt`. Host maps them to the existing `IconFont` constants. Omitted icons
retain the JS default and the original wire shape. Unknown names, paths, URLs,
raw glyphs and non-string inputs safely fall back to `js`; they never trigger
file, network or resource loading. The Host independently applies the fallback.

`markdownItems()` supplies `icon: 'markdown'`, so both the neutral Markdown and
Hexo adapters retain the previous U+E601 Markdown icon. A replacement snapshot
retains its icon. Icon-only changes update presentation under the existing
publication guard while retaining the exact command binding, model token and
search ordering; they do not rebuild name metadata. A new
Node session recreates the metadata from its provider. The icon never changes
the command kind, source identity, target, actions or search-name inputs.

Deploy the new Host and runtime together in a future approved window. The old
Host rejects unknown item fields; do not update only the watched runtime while
it is paired with that Host. This source task does not authorize deployment or
restarting the current Host/Node. Existing calls without `icon` remain valid.
