# ⚔️ Arena Forge (`v0.1.0`)

**Zero-NuGet `.NET 10` Blind Side-by-Side A/B Elo Arena, Deterministic Benchmark Suite & "Haven Certified" Model-Card Studio for the Ash Forge Sovereign Foundry.**

Arena Forge is the evaluation & certification bookend of the **Ash Forge** ecosystem (`Mind Forge`, `Diffusion Forge`, `LoRA Forge`, `Vocal Forge`, `Musical Forge`, `Video Forge`, `Data Forge`). Test every checkpoint you forge locally — before shipping or deploying into Haven — with cryptographic blind A/B testing, Bradley-Terry + Elo ratings with 95% confidence intervals, deterministic benchmarks, deep Zero-NaN GGUF/SafeTensors/WAV verification, and exportable **Haven Certified** model cards.

---

## ✨ Key Capabilities

- **⚔️ Blind Side-by-Side A/B Arena (Text, Audio, Video, Image)**:
  - Cryptographically randomizes Left/Right (`Slot A` vs `Slot B`) assignment using `RandomNumberGenerator`.
  - Strictly redacts model IDs, names, and filenames (`/api/media/{matchId}/a` & `/b`) over the wire until you vote (`Model A Wins`, `Model B Wins`, `Tie`, `Both Bad`).
  - Connects live to any local OpenAI-compatible server (`haven.cpp :11436`, `haven-server :18799`, Ollama `:11434`) or pairs local forged `.wav` / `.gif` / `.png` outputs.
- **🏆 Dual Elo + Bradley-Terry MLE Leaderboard (`±95% CI`)**:
  - Sequential dynamic-K Elo paired with iterative **Bradley-Terry Maximum Likelihood (MM algorithm)** and Fisher-Information `±95%` confidence intervals.
  - Append-only verifiable match history in `matches.jsonl` plus live `leaderboard.json`.
- **🧪 Deterministic 8-Case LLM Benchmark Suite**:
  - Evaluates strict raw JSON schema adherence, structured JSON arrays, multi-step arithmetic & 48 kHz audio buffer math, exact lowercase/word-count and prime-CSV instruction constraints, C# code synthesis, and transitive logic deduction.
  - Reports live **TTFT (ms)**, **decode throughput (tok/s)**, per-category breakdown, plus an offline deterministic profile mode for CI & smoke testing.
- **🛡️ Forged Weights & Media Certifier**:
  - Auto-discovers `.gguf`, `.safetensors`, `.wav`, `.gif`, and `.png` artifacts across `~/HavenSuite/workspaces/*` and `~/HavenSuite/models/`.
  - **GGUF v3 & SafeTensors Deep Scanner**: Validates magic headers, 32-byte alignment, tensor offset bounds, **0 NaN / 0 Inf** (`F32`, `F16`, `BF16`, `Q8_0` scales), and streaming **SHA-256**.
  - **48/24 kHz WAV Audio Quality Grader**: Measures RMS/Peak dBFS, clipping headroom, DC balance, stereo correlation, and loop seam discontinuity (dB).
- **📜 Publication-Ready "Haven Certified" Model Cards**:
  - Exports clean Markdown (`*.md`) + JSON (`*.json`) benchmark cards stamped with `HAVEN_CERTIFIED`, Elo/Bradley-Terry `±95% CI`, benchmark pass rate, latency, and SHA-256 weight digest.
- **🖥️ Native WPF Desktop Studio + Headless CLI + Web Workbench (`:18980`)**:
  - Zero external NuGet packages — 100% pure `.NET 10` BCL + WPF.

---

## 🚀 Quick Start

### Run the Native Desktop Studio (Windows)
```powershell
ArenaForge.exe
```
Starts the frameless dark-mode Gold/Amber WPF studio and embedded Web Workbench at **`http://127.0.0.1:18980`**.

### Run the Headless CLI / Web Server (Windows & Linux)
```bash
# Launch embedded HTTP API & Web Workbench on :18980
arena-forge serve --host 127.0.0.1 --port 18980

# Auto-discover local LLM endpoints and forged HavenSuite artifacts
arena-forge discover

# Run the 8-case deterministic LLM benchmark suite
arena-forge bench-llm --endpoint http://127.0.0.1:11436

# Deep-certify a GGUF, SafeTensors, WAV, GIF, or PNG file
arena-forge certify --file /path/to/model.gguf

# Print the Bradley-Terry & Elo leaderboard
arena-forge leaderboard

# Export a Haven Certified Markdown & JSON Model Card
arena-forge export-card --model haven-sovereign-pro --version v1.0.0
```

---

## 🏗️ Build & Test from Source

Requires the **.NET 10 SDK** (zero NuGet restore required):
```bash
dotnet build ArenaForge.slnx -c Release --nologo
dotnet run --project ArenaForge.Tests/ArenaForge.Tests.csproj -c Release --no-build
```

---

## 📜 License

Dual-licensed under **AGPL-3.0-only** or Commercial License (see [LICENSE](LICENSE)).
