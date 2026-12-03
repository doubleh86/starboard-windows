# CRT renderer

## Rendering policy

Inspected the installed, lockfile-pinned `@xterm/xterm` 6.0.0 source:

- `src/browser/CoreBrowserTerminal.ts`, `_createRenderer`: constructs `DomRenderer`.
  Starboard loads only Fit, Search and WebLinks addons, with no WebGL/canvas renderer.
- `src/browser/renderer/dom/DomRenderer.ts`: creates `.xterm-rows` inside
  `.xterm-screen`, with DOM rows and character spans. `_updateDimensions` sets
  screen and row dimensions. `DomRendererRowFactory.ts` fills those spans with text.
- `css/xterm.css`: `.xterm-helpers` (including textarea/IME) uses z-index 5;
  the scrollbar lives outside the rows. Search/status are pane siblings of the
  terminal mount; dialogs and editors are outside that mount.

Because this is DOM text, CSS `text-shadow` can provide a subtle 2px glow.
Each span uses its own `currentColor` at 28% opacity, preserving ANSI color identity.
This is a shadow, not a filter on the text or terminal surface. Existing cursor
shape/blink behavior remains unchanged; the effects add no animation.

`TerminalView` preserves `UseCrtEffects` when cloning the validated appearance.
`RendererProtocol.SerializeAppearanceMessage` delivers that same boolean for
`initialize` and `apply-appearance`. Existing/reconnected renderers and new tabs
consume the latest appearance. Missing values mean flat presentation. Palette
mapping and input/output/backpressure handlers remain unchanged.

Effects require both DOM rows and CSS support for the exact shadow/color-mix and
static gradient used here. Otherwise both decorations remain off and the supplied
palette remains in use. No renderer replacement or capability error is raised.
Every appearance application toggles the class explicitly, clearing stale effects
on flat themes, rollback or capability loss. A future renderer addon must retain
this fallback; CSS shadows do not illuminate canvas or WebGL glyphs.

The pseudo-element is attached to `.xterm-rows`, with a 4px repeating static
pattern and a single 4%-black line. A local isolated stacking context and clipping
keep it inside the terminal cell grid, below IME, search, status, editors and
dialogs, and outside the scrollbar. `pointer-events: none` preserves hit testing.
Glow can be clipped at row/cell-grid edges by xterm; it is deliberately weak.
The implementation relies on xterm's private CSS structure, so upgrades require
rechecking these boundaries. There are no observers, timers or per-output effects.
