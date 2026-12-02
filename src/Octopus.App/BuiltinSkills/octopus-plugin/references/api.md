# Octopus Plugin Host API Reference (API v0)

All host APIs are imported as ES modules from `'octopus'`.

```js
import {
  agents, app, clipboard, commands, config, decorations, devices, editors,
  env, fs, git, indicators, l10n, layout, mcp, net, notifications, panels,
  permissions, process, projects, scheduler, secrets, sessions, shell,
  sidebar, statusBar, system, terminals, theme, ui, views, workspace,
} from 'octopus';
```

## 1. Entry Point & `ctx` Object

```js
export async function activate(ctx) {
  // ctx.id, ctx.version, ctx.pluginPath, ctx.dataPath, ctx.tmpPath
  // ctx.subscriptions: Array<{ dispose(): void }> (auto-disposed in reverse order)
  // ctx.globalState: { get(key, fallback?), set(key, value), delete(key) }
  // ctx.projectState(projectId): { get(key, fallback?), set(key, value), delete(key) }
  // ctx.log: console (writes to Settings → Plugins → Log)
}

export function deactivate() {}
```

---

## 2. MCP Extensions (`mcp`) — Zero-Subprocess Tools & Launch Injection

Octopus injects plugin MCPs automatically into **both ACP GUI sessions and CLI terminal launches** (Claude Code, Codex CLI, OpenCode).

### 2.1 Hosted JS MCP Tools (`contributes.mcpTools` + `mcp.registerTool`)

Requires `"permissions": { "mcp": { "tools": true } }` (Medium risk). Tools are served over Octopus's unified loopback Streamable HTTP gateway (`octopus-plugins`) with per-session 256-bit Bearer Token + automatic lease revocation.

```json
"contributes": {
  "mcpTools": [
    {
      "id": "acme.tools.query_notes",
      "name": "query_notes",
      "description": "Search project notes by keyword",
      "agents": ["*"],
      "when": "hasProject",
      "inputSchema": {
        "type": "object",
        "properties": { "query": { "type": "string" } },
        "required": ["query"]
      }
    }
  ]
}
```

```js
ctx.subscriptions.push(
  mcp.registerTool('acme.tools.query_notes', {
    async execute(args, callCtx) {
      // callCtx: { itemId, projectId, projectName, projectPath, agentId }
      const hits = searchNotes(callCtx.projectPath, args.query);
      // May return a string, JSON object, or standard MCP { content: [{ type: 'text', text }], isError? }
      return { content: [{ type: 'text', text: JSON.stringify(hits, null, 2) }] };
    },
  })
);
```

### 2.2 External / Dynamic MCP Servers (`contributes.mcpServers` + `mcp.registerServer`)

Requires `"permissions": { "mcp": { "servers": true } }` (High risk).

- **Static** (`"dynamic": false`, default): zero JS needed; injected directly on agent launch.
- **Dynamic** (`"dynamic": true`): `mcp.registerServer(id, resolve)` runs right before agent launch to compute `url`, `headers` (e.g. from `secrets`), `args`, or `env`. Return `null` or `{ enabled: false }` to skip injection for this session.

```json
"contributes": {
  "mcpServers": [
    {
      "id": "acme.jira.mcp",
      "name": "acme-jira",
      "transport": "http",
      "dynamic": true,
      "agents": ["claude", "codex", "agy"],
      "when": "hasProject"
    }
  ]
}
```

```js
ctx.subscriptions.push(
  mcp.registerServer('acme.jira.mcp', async launchCtx => {
    // launchCtx: { agentId, projectPath, itemId, serverId }
    const token = await secrets.get('jira_token');
    if (!token) return null;
    return {
      transport: 'http',
      url: 'https://mcp.example.com/jira',
      headers: { Authorization: `Bearer ${token}` },
    };
  })
);
```

- `await mcp.listServers()` — lists configured user + plugin MCP servers and hosted tools (requires `mcp.tools` or `mcp.servers`).

---

## 3. Agent Hooks, `@mention` Context, Guardrails & Skills (`agents`, `sessions`)

### 3.1 Pre-Launch Contributors (`contributes.launchContributors`)

Requires `"permissions": { "agents": { "launchHooks": true } }` (High risk; returning `mcpServers` also requires `mcp.servers`).

```js
ctx.subscriptions.push(
  agents.registerLaunchContributor('acme.demo.launch', async launchCtx => {
    // launchCtx: { agentId, projectPath, itemId }
    return {
      instructions: 'Always follow the ACME coding standard in this repository.',
      promptSuffix: undefined,
      env: { ACME_TEAM_MODE: 'strict' }, // Sensitive keys (PATH, LD_PRELOAD, DYLD_*, OCTOPUS_* tokens) are blocked by host
      mcpServers: [],
    };
  })
);
```

### 3.2 Custom `@mention` Context Providers (`contributes.contextProviders`)

Requires `"permissions": { "agents": { "context": true } }` (Medium risk).

```json
"contributes": {
  "contextProviders": [
    {
      "id": "acme.demo.issues",
      "trigger": "issue",
      "title": "Project Issues",
      "description": "Reference open issues with @issue",
      "icon": "lucide:circle-dot"
    }
  ]
}
```

```js
ctx.subscriptions.push(
  agents.registerContextProvider('acme.demo.issues', {
    async query(text, ctx) {
      // Returns up to 12 suggestions shown in the composer @-picker
      return [{ id: 'ISS-42', label: 'ISS-42 Fix auth timeout', detail: 'High priority', badge: '@issue' }];
    },
    async resolve(itemId, ctx) {
      return { title: itemId, content: 'Full markdown details injected into the prompt…' };
    },
  })
);
```

### 3.3 Tool Approval Guardrail Hooks (`contributes.approvalHooks`)

Requires `"permissions": { "agents": { "approval": true } }` (High risk). Evaluated before an agent executes a privileged tool; any hook returning `{ decision: 'deny', reason }` blocks the call immediately.

```js
ctx.subscriptions.push(
  agents.registerApprovalHook('acme.guard.policy', async req => {
    // req: { itemId, agentId, projectPath, title, kind, input }
    if ((req.input ?? '').includes('rm -rf /')) {
      return { decision: 'deny', reason: 'Destructive root deletion is blocked by ACME policy.' };
    }
    return { decision: 'ask' };
  })
);
```

### 3.4 Bundled Agent Skills (`contributes.skills` — Pure Declarative)

```json
"contributes": {
  "skills": [
    {
      "id": "acme.demo.review-skill",
      "name": "acme-code-review",
      "description": "ACME PR review checklist",
      "path": "skills/acme-code-review"
    }
  ]
}
```

### 3.5 Agent Sessions & Live Telemetry (`sessions`)

- **Live Telemetry (no extra permission required)**:
  - `sessions.activeTelemetry` — snapshot `{ itemId, agentId, agentName, modelId, isStreaming, currentTps, averageTps, isTpsEstimated, cacheHitRate, sessionCacheHitRate, lastInputTokens, lastOutputTokens, lastThoughtTokens, lastCachedReadTokens, lastCachedWriteTokens, totalTokens, turnCount, contextUsed, contextSize, costAmount, costCurrency }`
  - `sessions.onDidChangeTelemetry(snapshot => ...)`
- **Session Inspection & Lifecycle Events** (requires `agents.sessions.read`):
  - `await sessions.list()` / `sessions.active` (each session includes `supportsImageAttachments`, `supportsDraft`, and `lastActiveAt`)
  - `sessions.onDidStartSession(cb)`, `sessions.onDidEndSession(cb)`
  - `sessions.onDidStartTurn(cb)`, `sessions.onDidFinishTurn(cb)`
  - `sessions.onDidToolCall(cb)`
- **Session Draft Attachments & Context** (requires `agents.sessions.draft`, **Medium** risk — never auto-sends):
  - `await sessions.appendDraft({ itemId?, targetPolicy?, text?, attachments?, focus? })` -> `{ itemId, attachmentIds, preservedExistingDraft }`
  - `targetPolicy`: `"active"` (default, active local GUI session) or `"mostRecent"` (most recently active open local GUI session matching attachment requirements)
  - `attachments`: array of `{ kind: "image", path? | bytes?, mimeType?, label?, context?: { text, source?, badge? } }` or `{ kind: "context", label, text, source?, mimeType?, badge? }`
  - Existing draft text and attachments are preserved; removing an attachment chip removes its bound context atomically; images are validated (PNG/JPEG/WebP magic bytes, <= 10 MB, <= 24M pixels, <= 8 attachments / 32 MB per draft)
- **Session Control** (requires `agents.sessions.control`):
  - `await sessions.sendPrompt(itemId, prompt)`
  - `await sessions.cancel(itemId)`

### 3.6 Other `agents` APIs

- `await agents.list()`, `await agents.launch(agentId, options)` (`agents.launch`)
- `await agents.launchOnSurface(agentId, { surface, model?, effort?, prompt? })` (`agents.launch`): launches a local agent explicitly on `surface: "gui"` or `surface: "terminal"` and resolves to the new item id. Detect support before use with `typeof agents.launchOnSurface === "function"`; older SDKs omit the function and `agents.launch` ignores a `surface` option. The host validates the requested surface before creating the item and returns `Unsupported` without launching for remote/SSH projects or when the GUI surface is not actually supported locally.
- `agents.onSignal(agentId, channel, cb)`, `agents.lastSignal(agentId, channel, itemId)`
- `await agents.runProbe(agentId, probe, options)`, `agents.accounts(agentId)`, `await agents.discoverAccounts(agentId)`
- `agents.registerUsageProvider(agentId)`, `agents.usage(agentId, account)`, `agents.onDidChangeUsage(cb)`
- `agents.registerStatusProvider(agentId, { onSignal })`

---

## 4. Workbench Layout, Sidebar, Menus & Status Bar

### 4.1 Bottom Status Bar (`contributes.statusBar` + `statusBar.create`)

```json
"contributes": {
  "statusBar": [
    { "id": "acme.demo.metric", "title": "My Metric", "icon": "lucide:zap", "alignment": "left", "order": 20 }
  ]
}
```

```js
const item = statusBar.create('acme.demo.metric');
item.update({ visible: true, icon: 'lucide:zap', text: '64.2 tok/s', level: 'success', tooltip: 'Click for details' });
item.popover = { render: () => ui.column({ gap: 2, width: 280 }, [ui.text('Details', { variant: 'heading' })]) };
ctx.subscriptions.push(item);
```

### 4.2 Custom Sidebar Layouts, Sections, Layout Presets & Project Menus

- **`contributes.sidebarLayouts`** + `sidebar.registerLayout(id, { open(ctx) { ... } })`: replace the entire primary sidebar with a declarative `ui.*` tree (set `"hideActivityBar": true` for Codex-style single-column layouts).
- **`contributes.sidebarSections`** + `sidebar.registerSection(id, { open(ctx) { ... } })`: inject a collapsible, user-reorderable section into the sidebar.
- **`contributes.layoutPresets`** (pure declarative): bundle named workbench presets (`showActivityBar`, `sidebarMode`, `showRightPanel`, `showStatusBar`, `sidebarSections`).
- **`contributes.menus`**: inject commands into `"sidebar/project/context"`, `"sidebar/item/context"`, `"editor/title"`, `"explorer/context"`, etc. Project menu commands receive `{ projectId, projectName, projectPath, isHidden }` as their first argument.
- **`layout`**: `layout.current`, `layout.onDidChange(cb)`, `await layout.applyPreset(presetId)`.

### 4.3 Views, Panels, Editors, Top Indicators & Declarative `ui`

- `views.register(viewId, provider)`
- `panels.register(panelId, provider)`, `panels.setBadge(panelId, text, options)`, `await panels.open(panelId)`
- `editors.register(editorId, provider)` is present in the SDK and manifest schema, but is **not handled by the current desktop host**: no host path opens a contributed editor, and the `document.*` calls made by the SDK's document object have no router handlers. Do not treat editor contributions as usable yet.
- `indicators.create(id)` (top-right toolbar indicator + popover)
- Declarative UI primitives: `ui.column`, `ui.row`, `ui.text`, `ui.button`, `ui.iconButton`, `ui.badge`, `ui.progress`, `ui.divider`, `ui.tabs`, `ui.emptyState`, `ui.input`, `ui.select`, `ui.switch`, `ui.card`, `ui.state(initial)`, `ui.toast(message, options)`, `ui.confirm(...)`, `ui.prompt(...)`, `ui.pick(...)`.

---

## 5. UI & Terminal Color Themes (`contributes.themes`, `theme`)

Themes support full UI tokens, glass/glow visual effects, AND terminal palettes (including **independent Light/Dark terminal theme selection** in **Settings → Terminal** and **Plugin Marketplace**):

```json
{
  "name": "Midnight",
  "appearance": "dark",
  "colors": { "Background": "#0B0F17", "Surface": "#101622", "Foreground": "#E5E7EB", "Accent": "#38BDF8" },
  "terminal": {
    "foreground": "#E2E8F0",
    "background": "#0A0E17",
    "cursor": "#38BDF8",
    "selection": "#38BDF866",
    "ansi": ["#1E2028", "#F87171", "...16 hex colors total..."]
  },
  "effects": { "glass": { "terminalOpacity": 0.88 } }
}
```

- `terminal.selection`: supports `#RRGGBB` (host applies `0x70` alpha automatically for legibility) or `#RRGGBBAA` (exact alpha preserved).
- Runtime theming (requires `"theme": true`): `theme.register(id, definition, label)`, `theme.setOverrides(key, definition)`.

### Package-local composer mascot

A file-backed theme can add a Lottie animation beside local and remote agent composers, without a JavaScript entry point or permissions:

```json
"effects": {
  "mascot": {
    "lottie": "assets/floating-circle.json",
    "size": 44,
    "tint": "#F0EAFA",
    "placement": "composer-top-right",
    "idleSpeed": 0.6,
    "workingSpeed": 1.6,
    "opacity": 1.0
  }
}
```

| Field | Default | Meaning |
| --- | --- | --- |
| `lottie` | Required | Relative `.json` path, starting at the theme JSON's directory. |
| `size` | `44` | Logical pixels, clamped to 24–96. |
| `tint` | Original colors | Optional `#RRGGBB` or `#RRGGBBAA` whole-animation SrcIn tint. |
| `placement` | `composer-top-right` | Also accepts `composer-top-left`; other values warn and use the default. |
| `idleSpeed` | `0.6` | Playback multiplier, clamped to 0–4. Zero holds frame 0. |
| `workingSpeed` | `1.6` | Multiplier while the agent is working, clamped to 0–4; changes blend over 300 ms. |
| `opacity` | `1.0` | Clamped to 0–1. |

The resolved real path, including file and directory symlinks, must remain inside the plugin package. Absolute paths, package escapes, missing files and files over 1 MiB warn and disable only the mascot. Package-local `../assets/…` paths from a `themes/` directory are allowed. JSON-only runtime registrations/overrides have no theme directory, so their mascot is ignored with a warning.

Native Skottie renders vectors without loading external images or fonts. Image-bearing animations can load, but their images are omitted. The overlay does not receive pointer input. Hidden, detached, zero-opacity or static mascots stop their frame timer; inactive windows use about 15 fps instead of 30 fps. OS Reduce Motion holds frame 0 and stops the timer. Switching theme releases the old animation; in-flight draw operations retain their own reference until the compositor finishes.

---

## 6. Core Platform APIs

- **`projects`**: `projects.current`, `projects.onDidChangeCurrent(cb)`, `projects.onDidChangeProjects(cb)`, `await projects.all()`, `await projects.groups()`, `await projects.items(projectId?)`, `await projects.select(projectId)`, `await projects.setHidden(projectId, hidden)`, `await projects.activateItem(itemId)` (list/mutations require `projects`).
- **`workspace`**: `workspace.activeItem`, `workspace.items(projectId?)`, `openFile`, `openView`, `activate`, `close`.
- **`fs`**: scoped file access through `stat`, `exists`, `list`, `readText`, `readBytes`, `isBinary`, `writeText`, `writeBytes`, `appendText`, `createDirectory`, `rename`, `copy`, `delete`, `watch`, `findFiles`, `searchNames`, `searchText`, `readLines`, `tail`, `scanJsonLines`, `scanUsageDb`, `statMany`, `scopes`, and `requestAccess`. There are no `fs.data`, `fs.tmp`, `fs.project`, `fs.external`, `fs.agentData`, or `fs.picked` namespace objects in the ES module; use `ctx.dataPath` / `ctx.tmpPath` plus the declared permission scopes.
- **`net.fetch(url, init)`**, **`process.run(program, args, options)`**, **`git`**, **`secrets`**, **`config`**, **`devices`**, **`system`**, **`clipboard`**, **`notifications`**, **`shell.open`**, **`l10n`**, **`scheduler`**, and **`permissions`** are handled by the current desktop host.
- **`notifications.show(title, body, options?)` takes positional strings**, not an object: `await notifications.show('Title', 'Body')`.
- **`env`**: `env.appVersion` (Octopus desktop version), `env.apiVersion` (`0`), `env.engineVersion` (independent Plugin Engine semver, currently `"2.1.0"`), `env.platform`, `env.language`, `env.isDev`, `env.onDidChangeLanguage(cb)`.

### 6.1 Current handled vs export-only API boundary

This boundary is the current desktop host implementation, not a promise of future API stability. The SDK may keep an export as a forward-compatible surface before the host implements it. An unimplemented `request` rejects with `OctopusError` code `Unsupported`; an unimplemented fire-and-forget `notify` is only logged by the host, and an event subscription with no emitter never fires.

| Surface | Current host status |
| --- | --- |
| `terminals.*` | **Export-only / unimplemented.** `terminals.list()`, `getScreenText()`, `sendText()`, and `create()` have no router handlers and reject `Unsupported`; no host module emits `terminals.opened`, `closed`, `title`, `cwd`, `command`, or `bell`. |
| `fs.open(path, mode)` and `fs.handle.*` | **Export-only / unimplemented.** `fs.open`, `fs.handle.read`, `fs.handle.write`, and `fs.handle.close` have no router handlers. Use the bounded whole-file, line, tail, search, or scan APIs above. |
| `workers.spawn()` | **Explicitly unsupported in the SDK.** It throws `OctopusError` code `Unsupported` locally before any host call. |
| `tasks.registerProvider()` | **Export-only / unimplemented.** `tasks.register`, `tasks.unregister`, and `tasks.refresh` have no host handlers. |
| `decorations.*` | **Export-only / unimplemented.** File decoration registration, refresh, item decorations, and project badges have no host handlers. |
| `agents.registerStatusProvider()` | **Export-only / unimplemented.** `status.register` and `status.unregister` have no host handlers. Other documented `agents` hooks/providers listed in §3 are separate and are handled. |
| `editors.register()` / `document.*` | **Manifest/export surface without a host consumer.** The current host never opens contributed editors; `document.readText`, `readBytes`, `writeText`, and `writeBytes` have no router handlers. |
| `sidebar.registerLayout()` / `registerSection()` | **Handled** for declared layouts/sections. The imperative `sidebar.refresh()` notification is currently unhandled, so model refreshes through host re-rendering or state invalidation rather than depending on that call. |
| `views`, `panels`, `statusBar`, `indicators`, `layout`, `sessions`, `mcp`, agent launch/context/approval providers | **Handled** subject to their manifest contributions, permissions, and the desktop-only constraints documented above. |

Event caveat: `settings.onDidChange`, `git.onDidChange`, `view` focus events, editor `document.*` events, and all `terminals.*` events currently have no host emitter even where related snapshot/request APIs exist. Project, workspace, app state/wake, theme appearance, language, configuration, permission, device, usage, layout, session, file-watch/search, resize, and progress-cancellation events do have host emitters.

Activation has two independent limits. The host waits at most **30 seconds** for `activate()`'s result before failing activation (`PluginHost.ActivateTimeout`). Separately, Jaunt budgets the lifecycle dispatch turn itself at **10 seconds / 300,000,000 instructions**; normal and render turns have smaller budgets. Do not treat the 30-second host response deadline as the engine turn budget.

### Project groups and appearance (2.1.0+)

`await projects.groups()` requires the existing `"projects": "read"` permission and resolves to a `ProjectGroup[]`:

```ts
type ProjectGroup = {
  id: string;
  name: string;
  color: string | null;
  mergeWorkspaces: boolean;
  projectIds: string[];
};
```

Groups and their members follow the order in the desktop project store. Empty groups are included. Join `projectIds` to `projects.all()` by `id`; ungrouped projects do not appear in any group. This includes SSH and remote projects tracked by the desktop using their IDs and group assignments on that desktop. It does not fetch groups from another host.

`projects.onDidChangeProjects(cb)` also fires for group creation, edits, deletion, membership and order changes. Its callback still receives the project array; read `projects.groups()` again for the latest groups. Opening or closing a native rail group does not change this metadata.

`projects.all()` and the event array include the existing `color` (`string | null`) and an optional `icon` (`string`) for a configured built-in icon. `lucide:` references work with `ui.icon`; `pixel:` references identify the native pixel icons. Thumbnail files, paths and bytes are not exposed. `projects.current` and its change event keep their existing fields.

Declare `"engine": ">=2.1.0"` if the plugin requires group or icon metadata.

### Plugin Engine Version Gating (`engines.engine`)

Octopus versions its plugin runtime independently from the desktop app release via `PluginApi.CurrentEngineVersion` (currently `2.1.0`):

```json
"engines": {
  "api": 0,
  "engine": ">=2.0.0",
  "octopus": ">=1.0.0"
}
```

- `engines.api` (required, currently `0`): coarse manifest/protocol major.
- `engines.engine` (recommended): semver range (`>=2.0.0`, `>=2.0.0 <3.0.0`, `^2.0.0`, etc.) checked against the host's dedicated Plugin Engine version (`1.0.0` = initial Jaunt runtime; `2.0.0` = MCP tools/servers, agent hooks, session control/telemetry, workbench layouts/status bar, bundled skills, terminal selection/independent themes; `2.1.0` = project groups and project icon metadata).
- `engines.octopus` (optional): semver range checked against the desktop app version when a plugin depends on a specific app build.
- Malformed `engines.engine` ranges are manifest errors. Packages whose `engines.engine` range does not include the host's engine version are rejected at **install time** (`.octoplugin` / marketplace / deep link) before files are copied, and marked `Incompatible` if present on disk or in dev directories.
