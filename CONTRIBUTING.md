# Contributing to Traygent

Contributions are welcome — especially **community language packs (`locale-pack`)** and **third-party AI agent adapters (`agent-adapter`)**!

## Contributing a Language Pack (`locale-pack`)

You do not need to recompile Traygent or touch C#/Rust code to add a language:
1. Copy `ui/Traygent.UI/Locales/en-US.json` and translate the values (preserve `{0}`, `{1}` placeholders).
2. Create a `manifest.json` following [docs/COMPONENT_SDK.md](docs/COMPONENT_SDK.md).
3. Validate and pack using `dock-ctl.exe`:
   ```powershell
   dock-ctl.exe component validate .\my-locale
   dock-ctl.exe component pack .\my-locale --out .\<lang-code>-1.0.0.tgcomp
   ```
4. Test by importing the `.tgcomp` file in **Traygent → Settings → Components & Updates → Import `.tgcomp`**.

## Contributing an Agent Adapter (`agent-adapter`)

1. Implement a standalone Protocol v1 hook binary or host plugin communicating over `\\.\pipe\Traygent.v1.<LogonSID>.hook` (see `contracts/v1/protocol.schema.json`).
2. Always respect fail-open safety: if `dock-hub` is unavailable or a deadline is reached, fall back cleanly to the host agent's native prompt.
3. Provide `manifest.json`, transparent PNG icon assets, and validate with `dock-ctl.exe component validate`.

## Pull Request Checklist

- `cargo test --workspace` passes with 0 failures
- `dotnet build ui/Traygent.UI/Traygent.UI.csproj -c Release -p:Platform=x64` builds with 0 warnings / 0 errors
- No personal paths, tokens, logs, or build artifacts included
