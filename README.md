<div align="center">

<img src="docs/assets/quo-icon.png" alt="Quo Icon" width="112" height="112" />

# Quo

**Native Windows 11 AI Quota & Token Usage Monitor**

Pure C# (.NET 9 / WPF) · Real-time Acrylic Glass · Hourly Analytics · Multi-Account

[![Release](https://img.shields.io/github/v/release/eamooooon/Quo?style=flat-square&color=49A3B0)](https://github.com/eamooooon/Quo/releases)
[![.NET 9](https://img.shields.io/badge/.NET-9.0-512BD4?style=flat-square)](https://dotnet.microsoft.com/download/dotnet/9.0)
[![Platform](https://img.shields.io/badge/Windows-10%20%2F%2011-0078D6?style=flat-square)](#download--install)
[![License](https://img.shields.io/badge/License-MIT-60BA7E?style=flat-square)](LICENSE)

</div>

---

## Preview

<p align="center">
  <img src="docs/assets/screenshot-dark.png" alt="Quo Single-Day 24-Hour Usage Breakdown" width="49%" />
  &nbsp;
  <img src="docs/assets/screenshot-range.png" alt="Quo Drag-to-Select Multi-Day Range Analytics" width="49%" />
</p>

<p align="center">
  <em>Left: Single-day 24-hour bar chart &amp; weekly reset cycles · Right: Drag-to-select multi-day range analytics</em>
</p>

---

## Highlights

- **Single-Process Pure C# Architecture** — Zero external CLI dependencies, instant startup via local snapshot caching, and sub-30ms incremental refreshes.
- **11 Native Providers** — Built-in support for OAuth, local desktop credentials, and API keys:
  | Category | Providers |
  | :--- | :--- |
  | **OAuth / Local Auth** | Codex (ChatGPT), Antigravity, Cursor (Windows DPAPI + AES-256-GCM), Claude Code, Gemini CLI, GitHub Copilot |
  | **API Key** | DeepSeek, OpenRouter, Kimi (Coding Plan & Moonshot), MiniMax, z.ai (BigModel GLM) |
- **Deep Local Token & Cost Analytics**
  - **Codex 4-layer incremental scanner** (`.jsonl`, `.jsonl.zst`, `archived_sessions`, `backup-*`, SQLite threads) with 64-bit stream resume and `>200k` tiered pricing
  - **Antigravity Protobuf + SQLite scanner** with per-model & per-session cache-hit tracking
  - **GitHub-style daily heatmap** with click-to-toggle & drag-to-select multi-day range inspection
  - **Borderless 24-hour & multi-day bar charts** with live hover token/cost readouts
  - **Hour-accurate weekly reset cycles** showing both current and previous reset cycle totals
- **Multi-Account Switching** — Manage multiple accounts per provider in Settings and switch instantly via the top segmented pill without overwriting local CLI credentials (`~/.codex/auth.json`).
- **Windows 11 Fluent Craft** — Real-time Acrylic glass with customizable opacity (`10%–95%`), light/dark taskbar-adaptive dual-bar tray icon (follow active app / selected provider / highest usage / custom bars), and per-provider quota warning alerts.

---

## Download & Install

1. Download **`Quo-v1.0.0-win-x64.zip`** from the [Releases](https://github.com/eamooooon/Quo/releases) page.
2. Extract the archive (keep `Quo.exe` and the `Resources/` folder together).
3. Run `Quo.exe` — it will appear in your Windows system tray.

> Requires [.NET 9 Desktop Runtime (x64)](https://dotnet.microsoft.com/download/dotnet/9.0) on Windows 10/11.

---

## Build from Source

```powershell
# Clone the repository
git clone https://github.com/eamooooon/Quo.git
cd Quo

# Build Release
dotnet build Quo.csproj -c Release

# Publish single-file executable
dotnet publish Quo.csproj -c Release -r win-x64 --self-contained false -p:PublishSingleFile=true -o publish\win-x64
```

---

## Acknowledgments

Originally inspired by and evolved from [CodexBar](https://github.com/steipete/CodexBar) by Peter Steinberger. Released under the [MIT License](LICENSE).
