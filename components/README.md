# Traygent Components Specification (v1)

Traygent separates the stable desktop core (`Traygent.exe` + `dock-hub.exe` + `dock-ctl.exe`) from independently versioned **components** (`.tgcomp` ZIP packages) that can be developed by either the official team or community contributors.

## Supported Component Kinds

| `kind` | Install Directory | Purpose |
| :--- | :--- | :--- |
| `agent-adapter` | `<DataRoot>/components/agent-adapter/<id>/<version>/` | Connects any AI Agent to `dock-hub` over Protocol v1 Named Pipe, providing icon assets, window/process matching, deep-link rules, and host bridge adapter/plugin. |
| `locale-pack` | `<DataRoot>/components/locale-pack/<locale-code>/<version>/` | Adds or overrides an interface language (e.g., `ja-JP`, `ko-KR`, `zh-TW`, `de-DE`) with a static `strings.json` dictionary. Missing keys automatically fall back to `en-US`. |

## Directory Structure of a `.tgcomp` Package

### Agent Adapter (`kind: "agent-adapter"`)
```text
manifest.json
assets/
  icon.png            # Required/recommended 128x128 transparent PNG
  icon-dark.png       # Optional dark-taskbar icon variant
payload/              # Standalone adapter executable (Scheme A) or host plugin files
```

### Locale Pack (`kind: "locale-pack"`)
```text
manifest.json
strings.json          # Flat key-value JSON matching ui/Traygent.UI/Locales/en-US.json
```

## Runtime Data Root Resolution Order
1. `TRAYGENT_DATA_DIR` environment variable
2. `<exe_dir>/data` when `<exe_dir>/portable.flag` exists (portable ZIP build)
3. `%LOCALAPPDATA%\Traygent` (standard Windows installer)
