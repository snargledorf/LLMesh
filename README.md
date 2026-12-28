# LLMesh

[![.NET 11](https://img.shields.io/badge/.NET-11.0-512BD4?logo=dotnet&logoColor=white)](https://dotnet.microsoft.com/)
[![Go 1.23+](https://img.shields.io/badge/Go-1.23%2B-00ADD8?logo=go&logoColor=white)](https://go.dev/)
[![Tailscale tsnet](https://img.shields.io/badge/Tailscale-tsnet-242424?logo=tailscale&logoColor=white)](https://tailscale.com/kb/1244/tsnet)
[![Platform](https://img.shields.io/badge/Platform-Cross--Platform-0078D4)](#quick-start)
[![License: MIT](https://img.shields.io/badge/License-MIT-yellow.svg)](LICENSE)

**LLMesh** is a cross-platform multi-node local LLM mesh utility inspired by **LM Link**. Share local OpenAI-compatible inference servers (**LM Studio**, **Ollama**, **`llama.cpp`**, etc.) across all your PCs over a private Tailscale network — with **no Docker, no WSL, no router port forwarding, no admin privileges, and no system-level VPN installation**.

---

## Highlights

- **Zero-friction private mesh** — embeds `tailscale.com/tsnet` in userspace with one-time **interactive browser login** (no auth keys or OAuth secrets required).
- **Single local OpenAI-compatible endpoint** — exposes `http://127.0.0.1:11435/v1` aggregating models from every online node on your mesh.
- **Zero-buffer SSE streaming** — forwards request and response streams with `FlushInterval: -1` (Go) and `HttpCompletionOption.ResponseHeadersRead` + `DisableBuffering()` (C#).
- **Smart collision routing** — prefers the local node for default model IDs and automatically exposes `model-id@hostname` aliases when multiple PCs host the same model.
- **Rich CLI** — powered by **Spectre.Console** and **Spectre.Console.Cli** with rounded status/model tables, option validation, and login panels.
- **Optional system service** — installs as a real **Windows Service (SCM)** or **Linux `systemd` service** (requiring Administrator/`sudo`) with automatic start at boot and automatic restart on failure.
- **Windows GUI installer** — self-contained **Inno Setup 6** wizard (`LLMesh-Setup-<version>-win-x64.exe`) with system `PATH` registration, starter config init, and optional Windows Service setup.

---

## Architecture

```mermaid
flowchart LR
    Agent["Local Agent / Editor"] -->|"http://127.0.0.1:11435/v1"| GW["LLMesh Gateway (Kestrel)"]
    GW -->|"Local model"| LocalLLM["LM Studio / Ollama / llama.cpp"]
    GW -->|"Remote model via proxy"| Proxy["tsnet-proxy (127.0.0.1:11437)"]
    Proxy <-->|"Encrypted Tailscale Mesh"| PeerSidecar["Remote tsnet-proxy (:11436)"]
    PeerSidecar -->|"127.0.0.1:11436"| PeerInbound["Remote LLMesh Inbound"]
    PeerInbound -->|"Local only"| RemoteLLM["Remote Inference Server"]
```

LLMesh splits cleanly into two small components:

1. **`src/tsnet-proxy/` (Go `tsnet` sidecar)**
   - Embeds `tailscale.com/tsnet` in userspace networking mode and persists node state in `%APPDATA%\llmesh\tsnet`.
   - Forwards inbound mesh HTTP/SSE traffic (`tsnet:<meshPort>`) directly to `http://127.0.0.1:<meshPort>` with `FlushInterval: -1`.
   - Exposes a local-only HTTP forward proxy (`CONNECT` + absolute-URI HTTP) and peer discovery API (`GET /peers`) on `127.0.0.1:<controlPort>`.
2. **`src/LLMesh/` (C# / .NET 11 application)**
   - Manages the `tsnet-proxy` child process lifecycle and interactive Tailscale login UX.
   - Polls configured local backends' `/models` endpoints and discovers online LLMesh peers via `GET /_llmesh/status`.
   - Aggregates models into a live catalog (`owned_by` set to the hosting node's hostname) and routes `/v1/chat/completions`, `/v1/completions`, and `/v1/embeddings` with OpenAI-formatted `400`/`404`/`503` errors.
   - Supports running interactively or headless via `Microsoft.Extensions.Hosting.WindowsServices` (Windows SCM), Task Scheduler, or `systemd`.

---

## Quick Start

### Option 1: Windows Installer

Run `LLMesh-Setup-<version>-win-x64.exe` (see [Building & Packaging](#building--packaging) to build it from source). The wizard lets you:

- Install to `Program Files\LLMesh`, add `LLMesh` to system `PATH`, and create a starter `config.json`.
- Optionally install LLMesh as a **Windows Service (SCM)** that starts automatically at boot with automatic restart on failure.
- When installing as a service, offers to run `llmesh login` on finish to authenticate the **already-running** service without port or state conflicts; otherwise offers to launch `llmesh up` interactively in user mode.

### Option 2: Build & Run from Source (Windows)

```powershell
# 1. Install .NET 11 SDK and Go via winget (one-time setup)
.\scripts\setup-dev-env.ps1

# 2. Build tsnet-proxy.exe, restore, compile .NET 11 solution, and run tests
.\build.ps1

# 3. Create starter config in %APPDATA%\llmesh\config.json
.\src\LLMesh\bin\Release\net11.0\LLMesh.exe init

# 4. Start LLMesh (opens browser for first-time Tailscale login; pass --no-browser to print URL only)
.\src\LLMesh\bin\Release\net11.0\LLMesh.exe up
```

In a second terminal while `llmesh up` is running:

```powershell
# View online nodes, direct vs DERP relay status, and hosted models
llmesh status

# View the aggregated model catalog across the mesh
llmesh models
```

*(Subsequent runs reconnect silently using the saved state in `%APPDATA%\llmesh\tsnet`.)*

---

## Connecting Clients & Coding Agents

Point any OpenAI-compatible client, editor, or coding agent at:

```text
Base URL: http://127.0.0.1:11435/v1
API Key:  not-required (use any placeholder value if a client requires one)
```

### Environment variables

```powershell
$env:OPENAI_BASE_URL = "http://127.0.0.1:11435/v1"
$env:OPENAI_API_KEY  = "llmesh"
```

### `curl` examples

```powershell
# List all models across the mesh
curl.exe http://127.0.0.1:11435/v1/models

# Stream a chat completion
curl.exe http://127.0.0.1:11435/v1/chat/completions `
  -H "Content-Type: application/json" `
  -d '{"model":"qwen2.5-coder","stream":true,"messages":[{"role":"user","content":"Hello!"}]}'
```

### Python (`openai` SDK)

```python
from openai import OpenAI

client = OpenAI(base_url="http://127.0.0.1:11435/v1", api_key="llmesh")

for chunk in client.chat.completions.create(
    model="llama3@gpu-rig",
    messages=[{"role": "user", "content": "Hello from LLMesh!"}],
    stream=True,
):
    print(chunk.choices[0].delta.content or "", end="")
```

### Model collision routing (`model-id@hostname`)

When only one node hosts a model, it is exposed by its raw ID (e.g., `qwen2.5-coder`). When multiple nodes host the same model ID:

- The **default route** (`llama3`) prefers the **local node** when available (otherwise the alphabetically first online remote hostname).
- **Namespaced aliases** (`llama3@workstation`, `llama3@gpu-rig`) are also exposed so you can target a specific machine explicitly. The `@hostname` suffix is stripped before forwarding upstream.

---

## CLI Reference

| Command | Description |
| --- | --- |
| `llmesh init` | Create a starter `config.json` in `%APPDATA%\llmesh` (use `--force` to overwrite). |
| `llmesh up` | Launch `tsnet-proxy`, handle login, run discovery, and start the `127.0.0.1:11435/v1` gateway. Pass `--daemon` (`-d`) to run detached in the background. |
| `llmesh down` | Stop a running LLMesh user daemon started with `llmesh up --daemon` (alias: `llmesh stop`). |
| `llmesh login` | Authenticate a running LLMesh daemon or system service with Tailscale via your browser. |
| `llmesh status` | Print a table of discovered mesh nodes, connection types (`direct` / `relay`), and hosted models. |
| `llmesh models` | Print the aggregated model catalog across the entire mesh. |
| `llmesh logout` | Sign out of Tailscale (revoking the node key via the running daemon or clearing saved state; use `--service` for the system service). |
| `llmesh install` | Install and start LLMesh as a system service (requires Administrator/`sudo`; alias for `llmesh service install`). |
| `llmesh uninstall` | Stop and remove the system service (requires Administrator/`sudo`; alias for `llmesh service uninstall`). |
| `llmesh service <cmd>` | Manage the system service: `install`, `uninstall`, `start`, `stop`, `status`. |

Common options: `--config <path>`, `--state-dir <path>`, `--hostname <name>`, `--gateway-port <port>`, `--mesh-tag <tag>`, `--no-browser`, `--no-start`, `--force`, `--name <name>`, `--log-file <path>`, `--service`, `-h` / `--help`.

### Running as a System Service

LLMesh installs as a real OS service (**Windows Service via SCM**, or **`systemd` unit on Linux**) requiring **Administrator / `sudo`**, giving you boot-time startup and **automatic restart on failure**:

```powershell
# Run from an elevated terminal (Administrator / sudo)
# 1. Install and start the service (creates %ProgramData%\LLMesh\config.json on Windows, /etc/llmesh/config.json on Linux)
llmesh install

# 2. Authenticate the running service with Tailscale (no conflict with the service!)
llmesh login

# 3. Inspect or control the service
llmesh service status
llmesh service stop
llmesh service start

# 4. Remove the service
llmesh uninstall
```

Service logs are written to `%ProgramData%\LLMesh\llmesh.log` on Windows (`/var/log/llmesh/llmesh.log` on Linux), or beside your custom `--config` file. If Tailscale requires login when running headless, the login URL is logged there.

---

## Configuration

Default location: `%APPDATA%\llmesh\config.json` (override with `--config <path>` or `LLMESH_CONFIG_DIR`).

| Field | Default | Description |
| --- | --- | --- |
| `hostname` | Machine name | Name advertised on your Tailscale network and returned in `owned_by`. |
| `gatewayPort` | `11435` | Localhost-only OpenAI-compatible gateway port (`127.0.0.1`). |
| `meshPort` | `11436` | Internal port exposed on `tsnet` and bound locally on `127.0.0.1`. |
| `controlPort` | `11437` | Localhost-only port for `tsnet-proxy` `/peers` API and forward proxy. |
| `pollIntervalSeconds` | `30` | Interval for polling local backends and remote peers. |
| `meshTag` | `null` | Optional Tailscale ACL tag filter (e.g., `tag:llmesh`). If `null`, discovers online peers on the same Tailscale account. |
| `sidecarPath` | `null` | Optional explicit path to `tsnet-proxy.exe`. |
| `stateDir` | `null` | Optional explicit directory for persistent `tsnet` state. |
| `backends` | LM Studio, Ollama, `llama.cpp`, Strata | List of local OpenAI-compatible servers (`name`, `baseUrl`, `enabled`, optional `type`, optional `apiKey`). |

<details>
<summary>Sample <code>config.json</code> (see <a href="config.sample.json">config.sample.json</a>)</summary>

```json
{
  "hostname": "my-pc",
  "gatewayPort": 11435,
  "meshPort": 11436,
  "controlPort": 11437,
  "pollIntervalSeconds": 30,
  "meshTag": null,
  "sidecarPath": null,
  "stateDir": null,
  "backends": [
    {
      "name": "LM Studio",
      "baseUrl": "http://127.0.0.1:1234/v1",
      "enabled": true
    },
    {
      "name": "Ollama",
      "baseUrl": "http://127.0.0.1:11434/v1",
      "enabled": true
    },
    {
      "name": "llama.cpp",
      "baseUrl": "http://127.0.0.1:8080/v1",
      "enabled": true
    },
    {
      "name": "Strata",
      "baseUrl": "http://127.0.0.1:47831/v1",
      "type": "strata",
      "enabled": true
    }
  ]
}
```

</details>

---

## Building & Packaging

### Prerequisites

- **.NET 11 SDK** (`net11.0`)
- **Go 1.23+** (to compile `src/tsnet-proxy/tsnet-proxy.exe`)
- **Inno Setup 6** (optional, for building the Windows installer)
- A **Tailscale account** (free personal plan works)

Install missing toolchains on Windows via `winget`:

```powershell
.\scripts\setup-dev-env.ps1                     # .NET 11 SDK + Go
.\scripts\setup-dev-env.ps1 -IncludeInnoSetup   # Also install Inno Setup 6
```

### Full build script (`build.ps1`)

```powershell
.\build.ps1                                                     # Check env, build sidecar + .NET 11, run tests
.\build.ps1 -Publish                                            # Also publish to artifacts\publish\win-x64
.\build.ps1 -Installer -Version 0.1.0                           # Also build Inno Setup installer
.\build.ps1 -Configuration Debug -SkipTests                     # Fast debug build without tests
.\build.ps1 -NoInstallDeps                                      # Fail instead of auto-installing missing tools
.\build.ps1 -NuGetSource "https://api.nuget.org/v3/index.json"  # Use a specific NuGet feed
```

### Building the Windows installer directly

```powershell
.\installer\build-installer.ps1 -Version 0.1.0 -InstallInnoSetup
```

Output: `artifacts\installer\LLMesh-Setup-0.1.0-win-x64.exe` (self-contained `win-x64`; pass `-FrameworkDependent` for a smaller installer requiring the .NET 11 runtime).

Silent install example:

```powershell
.\LLMesh-Setup-0.1.0-win-x64.exe /VERYSILENT /TASKS="addtopath,initconfig,installservice,service_start"
```

### Manual step-by-step build

```powershell
# 1. Build Go sidecar (copied automatically beside LLMesh.exe by dotnet build when present)
.\src\tsnet-proxy\build-sidecar.ps1

# 2. Build and test the .NET 11 solution
dotnet build src\LLMesh\LLMesh.sln
dotnet test src\LLMesh\LLMesh.sln
```

### Project Structure

```text
LLMesh/
├── build.ps1                     # End-to-end build, test, publish, and installer script
├── config.sample.json            # Sample node configuration
├── installer/
│   ├── LLMesh.iss                # Inno Setup 6 installer script (optional service tasks)
│   └── build-installer.ps1       # Sidecar + self-contained publish + ISCC wrapper
├── scripts/
│   └── setup-dev-env.ps1         # WinGet installer for .NET 11 SDK, Go, and Inno Setup
└── src/
    ├── tsnet-proxy/              # Minimal Go userspace Tailscale sidecar
    │   ├── go.mod / go.sum
    │   ├── main.go
    │   └── build-sidecar.ps1
    ├── LLMesh/                   # .NET 11 application (Spectre.Console.Cli + Kestrel)
    │   ├── Cli/                  # init, up, status, models, install, uninstall, service
    │   ├── Config/               # JSON config loader/writer and defaults
    │   ├── Discovery/            # Local backend poller, peer discovery, model catalog
    │   ├── Hosting/              # BackgroundService worker host + file logger
    │   ├── Models/               # POCOs, DTOs, and manual mappers
    │   ├── Routing/              # Unbuffered SSE streaming reverse proxy + Kestrel hosts
    │   ├── Services/             # Windows (Task Scheduler / SCM) & Linux (systemd) managers
    │   └── Sidecar/              # Managed tsnet-proxy lifecycle + /peers client
    └── LLMesh.Tests/             # xUnit tests (catalog, SSE streaming, CLI, services)
```

---

## Security & Networking Notes

- **Loopback-only local listeners** — the OpenAI gateway (`127.0.0.1:11435`), inbound target (`127.0.0.1:11436`), and sidecar control/proxy port (`127.0.0.1:11437`) bind strictly to `127.0.0.1`, never `0.0.0.0`.
- **Encrypted Tailscale transport** — peer-to-peer traffic travels exclusively over your private tailnet (direct WireGuard P2P or DERP relay) with no public ports opened on your router.
- **Account / ACL tag scoping** — by default only online peers on the same Tailscale account are returned; set `meshTag` (e.g., `tag:llmesh`) to restrict discovery to tagged nodes.
- **No inbound mesh relay loops** — inbound `/v1/*` requests arriving on port `11436` resolve strictly against the local node's hosted models and never proxy back out to the mesh.
- **Backend API keys stay local** — optional `apiKey` values in `config.json` are attached only when calling that node's local backend and are never exposed via `/_llmesh/status` or forwarded to remote peers.

---

## License

LLMesh is licensed under the [MIT License](LICENSE).
