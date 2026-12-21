# Traygent Community Component & Language Pack SDK (v1)

Traygent separates its stable Windows 11 core (`Traygent.exe` + `dock-hub.exe` + `dock-ctl.exe`) from independently distributed **`.tgcomp` component packages**. Both official adapters and third-party community extensions use the exact same format and lifecycle commands.

## 1. Component Types

| `kind` | Description | Risk / Trust Model |
| :--- | :--- | :--- |
| `locale-pack` | Adds an extra UI language (`ja-JP`, `ko-KR`, `zh-TW`, `de-DE`, etc.) via static JSON strings. | Pure static data, zero executable code. Missing keys automatically fall back to `en-US`. |
| `agent-adapter` | Bridges any AI Agent to `dock-hub` over Protocol v1 Named Pipe (`Traygent.v1.<LogonSID>.hook`). | Ships either a standalone hook adapter binary (`hook-adapter`) or a native host plugin (`host-plugin`), plus icon assets and window/process matching rules. |

---

## 2. Building a Community Language Pack (`locale-pack`)

### Step 1: Prepare folder
```text
my-ja-jp/
├── manifest.json
└── strings.json
```

**`manifest.json`**:
```json
{
  "schema_version": 1,
  "kind": "locale-pack",
  "id": "ja-JP",
  "display_name": "Japanese",
  "version": "1.0.0",
  "author": "Your Name / GitHub Handle",
  "trust_tier": "community",
  "description": "Japanese UI translation for Traygent",
  "min_core_version": "0.1.0",
  "locale": {
    "code": "ja-JP",
    "native_name": "日本語",
    "fallback": "en-US",
    "strings_file": "strings.json"
  }
}
```

**`strings.json`**:
Copy `ui/Traygent.UI/Locales/en-US.json` as your baseline template and translate the values (keep `{0}`, `{1}` format placeholders intact).

### Step 2: Validate & Pack
```powershell
dock-ctl.exe component validate .\my-ja-jp
dock-ctl.exe component pack .\my-ja-jp --out .\ja-JP-1.0.0.tgcomp
```

### Step 3: Install in Traygent
Open **Traygent → Settings → Components & Updates → Import `.tgcomp`** and select `ja-JP-1.0.0.tgcomp`. Switch immediately in **Language Packs → Use Now** or **Settings → Appearance → Language** (no restart required).

---

## 3. Building a Community Agent Adapter (`agent-adapter`)

### Folder layout
```text
my-agent/
├── manifest.json
├── assets/
│   ├── icon.png         # 128x128 transparent PNG (light taskbar / default)
│   └── icon-dark.png    # Optional dark taskbar variant
└── payload/
    └── adapter-myagent.exe   # Standalone Protocol v1 hook binary (or host plugin folder)
```

### Protocol v1 Contract (`dock-hub`)
Any adapter connects to `\\.\pipe\Traygent.v1.<LogonSID>.hook` using length-prefixed (`u32 LE`) UTF-8 JSON `Envelope` frames (`v: 1`):
- `agent`: open lowercase string matching `manifest.json` `id` (e.g., `"claude_code"`, `"cursor"`, `"aider"`).
- `adapter`: adapter identifier (e.g., `"claude-code-v1"`).
- Declare accurate `capabilities` (`can_approve_once`, `can_deny_once`, `is_native_gate`, etc.) and always **fail-open** (return delegate/empty output) if `dock-hub` is offline or deadline expires.

### Validate, Pack, & Publish to a Registry
```powershell
dock-ctl.exe component validate .\my-agent
dock-ctl.exe component pack .\my-agent --out .\dist\my-agent-1.0.0.tgcomp
dock-ctl.exe component build-registry --dir .\dist --base-url https://example.com/releases/v1 --out .\dist\registry.json
```

Users can point Traygent at any custom or mirrored registry via the `TRAYGENT_REGISTRY_URL` environment variable, or import `.tgcomp` packages offline.
