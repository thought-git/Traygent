use std::path::PathBuf;

use dock_ctl::agents::{probe_all, user_home};
use dock_ctl::component_debug::{
    doctor_components, init_component_scaffold, test_component_dir, watch_component_dir,
};
use dock_ctl::component_mgr::{
    build_registry_index, install_component, list_installed_components, pack_component,
    parse_component_kind, rollback_component, uninstall_component, validate_package,
};
use dock_ctl::hooks_config::{
    merge_codex_hooks, remove_codex_hooks, render_antigravity_hooks_json,
    render_antigravity_plugin_json, render_dsh_claude_hooks_json, write_with_backup,
};
use dock_ctl::taskbar_poc::probe_taskbar;

fn default_hook_exe() -> PathBuf {
    if let Ok(exe) = std::env::current_exe()
        && let Some(dir) = exe.parent()
    {
        let sibling = dir.join("dock-hook.exe");
        if sibling.exists() {
            return sibling;
        }
    }
    PathBuf::from("dock-hook.exe")
}

fn main() {
    let args: Vec<String> = std::env::args().collect();
    let cmd = args.get(1).map(String::as_str).unwrap_or("help");

    match cmd {
        "probe" => {
            let results = probe_all();
            println!("{}", serde_json::to_string_pretty(&results).unwrap());
        }
        "probe-taskbar" => {
            let report = probe_taskbar();
            println!("{}", serde_json::to_string_pretty(&report).unwrap());
        }
        "render-hooks" => {
            let hook_exe = parse_flag(&args, "--hook-exe")
                .map(PathBuf::from)
                .unwrap_or_else(default_hook_exe);
            let bundle = serde_json::json!({
                "hook_exe": hook_exe.display().to_string(),
                "antigravity_plugin": render_antigravity_plugin_json(),
                "antigravity_hooks": render_antigravity_hooks_json(&hook_exe),
                "codex_hooks": merge_codex_hooks(None, &hook_exe),
                "dsh_claude_hooks": render_dsh_claude_hooks_json(&hook_exe),
            });
            println!("{}", serde_json::to_string_pretty(&bundle).unwrap());
        }
        "install" => {
            let target = parse_flag(&args, "--agent").unwrap_or_else(|| "all".into());
            let apply = args.iter().any(|a| a == "--apply");
            let hook_exe = parse_flag(&args, "--hook-exe")
                .map(PathBuf::from)
                .unwrap_or_else(default_hook_exe);
            let Some(home) = user_home() else {
                eprintln!("USERPROFILE not set");
                std::process::exit(1);
            };
            run_install(&home, &target, &hook_exe, apply);
        }
        "uninstall" => {
            let target = parse_flag(&args, "--agent").unwrap_or_else(|| "all".into());
            let apply = args.iter().any(|a| a == "--apply");
            let Some(home) = user_home() else {
                eprintln!("USERPROFILE not set");
                std::process::exit(1);
            };
            run_uninstall(&home, &target, apply);
        }
        "component" => {
            run_component_cli(&args[2..]);
        }
        _ => {
            println!(
                "Usage:\n  dock-ctl probe\n  dock-ctl probe-taskbar\n  dock-ctl render-hooks [--hook-exe <path>]\n  dock-ctl install --agent <antigravity|codex|dsh|all> [--apply]\n  dock-ctl uninstall --agent <antigravity|codex|dsh|all> [--apply]\n  dock-ctl component <validate|pack|install|rollback|uninstall|list|build-registry> ..."
            );
        }
    }
}

fn parse_flag(args: &[String], flag: &str) -> Option<String> {
    args.windows(2).find(|w| w[0] == flag).map(|w| w[1].clone())
}

fn run_component_cli(args: &[String]) {
    let sub = args.first().map(String::as_str).unwrap_or("help");
    let data_dir = parse_flag(args, "--data-dir").map(PathBuf::from);
    let skip_host = args.iter().any(|a| a == "--skip-host-config");

    match sub {
        "validate" => {
            let Some(src) = args.get(1) else {
                eprintln!("Usage: dock-ctl component validate <dir_or_tgcomp> [--data-dir <dir>]");
                std::process::exit(2);
            };
            let report = validate_package(std::path::Path::new(src), data_dir.as_deref());
            println!("{}", serde_json::to_string_pretty(&report).unwrap());
            if !report.ok {
                std::process::exit(1);
            }
        }
        "pack" => {
            let Some(src) = args.get(1) else {
                eprintln!("Usage: dock-ctl component pack <source_dir> --out <file.tgcomp>");
                std::process::exit(2);
            };
            let Some(out) = parse_flag(args, "--out") else {
                eprintln!("--out <file.tgcomp> is required");
                std::process::exit(2);
            };
            match pack_component(std::path::Path::new(src), std::path::Path::new(&out)) {
                Ok(res) => println!("{}", serde_json::to_string_pretty(&res).unwrap()),
                Err(e) => {
                    eprintln!("{{\"ok\":false,\"error\":{}}}", serde_json::to_string(&e).unwrap());
                    std::process::exit(1);
                }
            }
        }
        "install" => {
            let Some(src) = args.get(1) else {
                eprintln!("Usage: dock-ctl component install <tgcomp_or_dir> [--sha256 <hex>] [--data-dir <dir>] [--skip-host-config]");
                std::process::exit(2);
            };
            let sha = parse_flag(args, "--sha256");
            match install_component(
                std::path::Path::new(src),
                sha.as_deref(),
                data_dir.as_deref(),
                skip_host,
            ) {
                Ok(res) => println!("{}", serde_json::to_string_pretty(&res).unwrap()),
                Err(e) => {
                    eprintln!("{{\"ok\":false,\"error\":{}}}", serde_json::to_string(&e).unwrap());
                    std::process::exit(1);
                }
            }
        }
        "rollback" => {
            let kind = parse_flag(args, "--kind").and_then(|s| parse_component_kind(&s));
            let id = parse_flag(args, "--id");
            let (Some(kind), Some(id)) = (kind, id) else {
                eprintln!("Usage: dock-ctl component rollback --kind <agent-adapter|locale-pack> --id <id> [--data-dir <dir>] [--skip-host-config]");
                std::process::exit(2);
            };
            match rollback_component(kind, &id, data_dir.as_deref(), skip_host) {
                Ok(res) => println!("{}", serde_json::to_string_pretty(&res).unwrap()),
                Err(e) => {
                    eprintln!("{{\"ok\":false,\"error\":{}}}", serde_json::to_string(&e).unwrap());
                    std::process::exit(1);
                }
            }
        }
        "uninstall" => {
            let kind = parse_flag(args, "--kind").and_then(|s| parse_component_kind(&s));
            let id = parse_flag(args, "--id");
            let (Some(kind), Some(id)) = (kind, id) else {
                eprintln!("Usage: dock-ctl component uninstall --kind <agent-adapter|locale-pack> --id <id> [--data-dir <dir>] [--skip-host-config]");
                std::process::exit(2);
            };
            match uninstall_component(kind, &id, data_dir.as_deref(), skip_host) {
                Ok(res) => println!("{}", serde_json::to_string_pretty(&res).unwrap()),
                Err(e) => {
                    eprintln!("{{\"ok\":false,\"error\":{}}}", serde_json::to_string(&e).unwrap());
                    std::process::exit(1);
                }
            }
        }
        "list" => {
            let items = list_installed_components(data_dir.as_deref());
            println!("{}", serde_json::to_string_pretty(&items).unwrap());
        }
        "build-registry" => {
            let Some(dir) = parse_flag(args, "--dir") else {
                eprintln!("Usage: dock-ctl component build-registry --dir <dist_dir> [--base-url <url>] --out <registry.json>");
                std::process::exit(2);
            };
            let out = parse_flag(args, "--out").unwrap_or_else(|| "registry.json".into());
            let base_url = parse_flag(args, "--base-url").unwrap_or_default();
            match build_registry_index(
                std::path::Path::new(&dir),
                &base_url,
                std::path::Path::new(&out),
                data_dir.as_deref(),
            ) {
                Ok(idx) => println!("{}", serde_json::to_string_pretty(&idx).unwrap()),
                Err(e) => {
                    eprintln!("{{\"ok\":false,\"error\":{}}}", serde_json::to_string(&e).unwrap());
                    std::process::exit(1);
                }
            }
        }
        "init" => {
            let kind = args.get(1).and_then(|s| parse_component_kind(s));
            let id = args.get(2).cloned();
            let out = parse_flag(args, "--out");
            let (Some(kind), Some(id), Some(out)) = (kind, id, out) else {
                eprintln!("Usage: dock-ctl component init <agent-adapter|locale-pack|theme-pack|extension-pack> <id> --out <dir>");
                std::process::exit(2);
            };
            match init_component_scaffold(kind, &id, std::path::Path::new(&out)) {
                Ok(res) => println!("{}", serde_json::to_string_pretty(&res).unwrap()),
                Err(e) => {
                    eprintln!("{{\"ok\":false,\"error\":{}}}", serde_json::to_string(&e).unwrap());
                    std::process::exit(1);
                }
            }
        }
        "test" => {
            let Some(src) = args.get(1) else {
                eprintln!("Usage: dock-ctl component test <component_dir> [--event stop|approval|error|start]");
                std::process::exit(2);
            };
            let evt = parse_flag(args, "--event").unwrap_or_else(|| "stop".into());
            let res = test_component_dir(std::path::Path::new(src), &evt);
            println!("{}", serde_json::to_string_pretty(&res).unwrap());
            if !res.ok {
                std::process::exit(1);
            }
        }
        "watch" => {
            let Some(src) = args.get(1) else {
                eprintln!("Usage: dock-ctl component watch <component_dir> [--data-dir <dir>]");
                std::process::exit(2);
            };
            if let Err(e) = watch_component_dir(std::path::Path::new(src), data_dir.as_deref()) {
                eprintln!("{{\"ok\":false,\"error\":{}}}", serde_json::to_string(&e).unwrap());
                std::process::exit(1);
            }
        }
        "doctor" => {
            let report = doctor_components(data_dir.as_deref());
            println!("{}", serde_json::to_string_pretty(&report).unwrap());
            if !report.ok {
                std::process::exit(1);
            }
        }
        _ => {
            println!(
                "Usage:\n  dock-ctl component init <agent-adapter|locale-pack|theme-pack|extension-pack> <id> --out <dir>\n  dock-ctl component validate <dir_or_tgcomp>\n  dock-ctl component test <component_dir> [--event stop|approval|error|start]\n  dock-ctl component watch <component_dir> [--data-dir <dir>]\n  dock-ctl component doctor [--data-dir <dir>]\n  dock-ctl component pack <source_dir> --out <file.tgcomp>\n  dock-ctl component install <tgcomp_or_dir> [--sha256 <hex>] [--data-dir <dir>] [--skip-host-config]\n  dock-ctl component rollback --kind <kind> --id <id>\n  dock-ctl component uninstall --kind <kind> --id <id>\n  dock-ctl component list [--data-dir <dir>]\n  dock-ctl component build-registry --dir <dist_dir> [--base-url <url>] --out <registry.json>"
            );
        }
    }
}

fn run_install(home: &std::path::Path, target: &str, hook_exe: &std::path::Path, apply: bool) {
    let mode = if apply { "APPLY" } else { "DRY-RUN" };
    if matches!(target, "all" | "antigravity") {
        let dir = home
            .join(".gemini")
            .join("config")
            .join("plugins")
            .join("traygent");
        let p_json = dir.join("plugin.json");
        let h_json = dir.join("hooks.json");
        println!("[{mode}] Antigravity plugin -> {}", dir.display());
        if apply {
            let _ = write_with_backup(
                &p_json,
                &serde_json::to_string_pretty(&render_antigravity_plugin_json()).unwrap(),
            )
            .expect("write plugin.json");
            let _ = write_with_backup(
                &h_json,
                &serde_json::to_string_pretty(&render_antigravity_hooks_json(hook_exe)).unwrap(),
            )
            .expect("write hooks.json");
        }
    }
    if matches!(target, "all" | "codex") {
        let path = home.join(".codex").join("hooks.json");
        let existing = std::fs::read_to_string(&path)
            .ok()
            .and_then(|s| serde_json::from_str::<serde_json::Value>(&s).ok());
        let merged = merge_codex_hooks(existing.as_ref(), hook_exe);
        println!(
            "[{mode}] Codex hooks -> {} (remember to trust once via /hooks in Codex)",
            path.display()
        );
        if apply {
            let bak = write_with_backup(&path, &serde_json::to_string_pretty(&merged).unwrap())
                .expect("write codex hooks.json");
            if let Some(b) = bak {
                println!("  backup: {}", b.display());
            }
        }
    }
    if matches!(target, "all" | "dsh") {
        let path = home.join(".dsh").join("traygent-hooks.json");
        println!(
            "[{mode}] DeepSeek Harness bridge hooks -> {}",
            path.display()
        );
        if apply {
            let _ = write_with_backup(
                &path,
                &serde_json::to_string_pretty(&render_dsh_claude_hooks_json(hook_exe)).unwrap(),
            )
            .expect("write dsh hooks.json");
        }
    }
}

fn run_uninstall(home: &std::path::Path, target: &str, apply: bool) {
    let mode = if apply { "APPLY" } else { "DRY-RUN" };
    if matches!(target, "all" | "antigravity") {
        let dir = home
            .join(".gemini")
            .join("config")
            .join("plugins")
            .join("traygent");
        println!(
            "[{mode}] Remove Antigravity plugin dir -> {}",
            dir.display()
        );
        if apply && dir.exists() {
            let _ = std::fs::remove_dir_all(&dir);
        }
    }
    if matches!(target, "all" | "codex") {
        let path = home.join(".codex").join("hooks.json");
        println!(
            "[{mode}] Remove Traygent entries from -> {}",
            path.display()
        );
        if apply
            && let Ok(raw) = std::fs::read_to_string(&path)
            && let Ok(val) = serde_json::from_str::<serde_json::Value>(&raw)
        {
            let cleaned = remove_codex_hooks(&val);
            let _ = write_with_backup(&path, &serde_json::to_string_pretty(&cleaned).unwrap());
        }
    }
    if matches!(target, "all" | "dsh") {
        let path = home.join(".dsh").join("traygent-hooks.json");
        println!(
            "[{mode}] Remove DeepSeek Harness hooks -> {}",
            path.display()
        );
        if apply && path.exists() {
            let _ = std::fs::remove_file(&path);
        }
    }
}
