# Quo

A lightweight, native Windows 11 (.NET 9 / WPF) system-tray AI quota & token usage monitor with real-time Acrylic glass, hourly analytics, and multi-account support.

> Pure C# single-process architecture — zero external CLI dependencies.

## Features

- **11 Native Providers**:
  - **OAuth / Local Auth**: Codex (ChatGPT), Antigravity, Cursor (Windows SafeStorage DPAPI/AES-GCM), Claude Code, Gemini CLI, GitHub Copilot
  - **API Key**: DeepSeek, OpenRouter, Kimi (Coding Plan & Moonshot balance), MiniMax, z.ai (BigModel GLM)
- **Fast Local Incremental Scanners**:
  - **Codex**: 4-layer history coverage (`.jsonl`, `.jsonl.zst`, `archived_sessions`, `backup-*`, SQLite threads) with 64-bit stream resume & `>200k` tiered pricing
  - **Antigravity**: Protobuf + SQLite conversation scanner with sub-30ms warm refreshes
- **Rich Visual Analytics**:
  - GitHub-style daily token heatmap with drag-to-select multi-day range inspection
  - Borderless 24-hour / multi-day token bar charts with live hover details
  - Hour-accurate weekly reset cycle summaries (this cycle & last cycle)
  - Per-session & per-model breakdowns with cache hit rates
- **Multi-Account Management**:
  - Store multiple accounts per provider in `%APPDATA%\CodexBar\accounts.json`
  - Quick segmented switcher in the flyout panel without modifying local CLI auth files
- **Native Windows 11 Fluent UI**:
  - Real-time Acrylic glass flyout with customizable opacity (`10%–95%`)
  - Adaptive tray icon (light/dark taskbar support, follow active app / selected provider / highest usage / custom top & bottom bars)
  - Per-provider quota warning thresholds & native Windows toast/balloon alerts

## Build & Publish

Requires [.NET 9 SDK](https://dotnet.microsoft.com/download/dotnet/9.0) on Windows 10/11.

```powershell
# Build Release
dotnet build Quo.csproj -c Release

# Publish single-file executable
dotnet publish Quo.csproj -c Release -r win-x64 --self-contained false -p:PublishSingleFile=true -o publish\win-x64
```

## Acknowledgments

Originally inspired by and evolved from [CodexBar](https://github.com/steipete/CodexBar) by Peter Steinberger. Licensed under the [MIT License](LICENSE).
