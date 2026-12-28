# LLMesh

**LLMesh** is a native Windows-compatible (and cross-platform) multi-node local LLM mesh utility inspired by **LM Link**. It lets multiple PCs share local OpenAI-compatible inference servers (LM Studio, Ollama, `llama.cpp`, etc.) over a private Tailscale network — with **no Docker, no WSL, no router port forwarding, no admin privileges, and no system-level VPN installation**.

## Architecture

LLMesh uses a two-part sidecar architecture:

1. **`src/tsnet-proxy/` (Go `tsnet` sidecar)**
   - Embeds `tailscale.com/tsnet` in userspace networking mode.
   - Joins your tailnet using **interactive browser login** (no auth keys or OAuth secrets required) and persists node state in `%APPDATA%\llmesh\tsnet`.
   - Forwards inbound mesh HTTP/SSE traffic (`tsnet:<meshPort>`) directly to `http://127.0.0.1:<meshPort>` with zero buffering (`FlushInterval: -1`).
   - Exposes a local-only HTTP forward proxy (`CONNECT` + absolute-URI HTTP) and peer discovery API (`GET /peers`) on `127.0.0.1:<controlPort>`.
2. **`src/LLMesh/` (C# / .NET 11 application)**
   - Uses **Spectre.Console** and **Spectre.Console.Cli** for command parsing, help generation, validation, login panels, and rounded status/model tables.
   - Manages the `tsnet-proxy` child process lifecycle and interactive Tailscale login UX.
   - Periodically polls configured local backends' `/models` endpoints and discovers online LLMesh peers via `GET /_llmesh/status`.
   - Aggregates models across the mesh into a unified catalog with `owned_by` set to the hosting node's hostname and `model-id@hostname` aliases on collisions.
   - Serves a local OpenAI-compatible gateway strictly on **`http://127.0.0.1:11435/v1`** with zero-buffer SSE streaming (`HttpCompletionOption.ResponseHeadersRead` + `DisableBuffering()`).

## Prerequisites

- **.NET 11 SDK** to build and run `LLMesh` (`net11.0`).
- **Go 1.23+** to compile the `tsnet-proxy.exe` sidecar (one-time build).
- A **Tailscale account** (free personal plan works).

On Windows, you can install **.NET 11 SDK** and **Go** automatically with `winget`:

```powershell
.\scripts\setup-dev-env.ps1
```

## Build Instructions (Windows)

### One-command full build

Run the root build script to verify the environment, install missing `.NET 11 SDK` / `Go` dependencies via `winget`, compile `tsnet-proxy.exe`, restore/build the `.NET 11` solution, and run the tests:

```powershell
.\build.ps1
```

Common options:

```powershell
.\build.ps1 -Publish                                         # Also publish to artifacts\publish\win-x64
.\build.ps1 -Configuration Debug -SkipTests                  # Fast debug build without tests
.\build.ps1 -NoInstallDeps                                   # Fail instead of auto-installing missing tools
.\build.ps1 -NuGetSource "https://api.nuget.org/v3/index.json" # Use a specific NuGet feed
```

### Manual step-by-step build

#### 1. Build the Go `tsnet` sidecar

```powershell
.\src\tsnet-proxy\build-sidecar.ps1
```

This runs `go mod tidy` and compiles `src\tsnet-proxy\tsnet-proxy.exe` for `windows/amd64`. Pass `-CopyToApp` to copy the binary into existing `src\LLMesh\bin\...\net11.0\` folders.

*(When `tsnet-proxy.exe` exists at `src\tsnet-proxy\tsnet-proxy.exe`, `dotnet build` automatically copies it beside `LLMesh.exe`.)*

#### 2. Build and test the .NET 11 solution

```powershell
dotnet build src\LLMesh\LLMesh.sln
dotnet test src\LLMesh\LLMesh.sln
```

## Quick Start

### 1. Initialize configuration

```powershell
dotnet run --project src\LLMesh\LLMesh.csproj -- init
```

This creates `%APPDATA%\llmesh\config.json` (see [config.sample.json](config.sample.json) for reference). Edit the `backends` array if your local servers run on custom ports or require an API key.

### 2. Start LLMesh

```powershell
dotnet run --project src\LLMesh\LLMesh.csproj -- up
```

On first run, `LLMesh` prints the interactive Tailscale login URL (`https://login.tailscale.com/a/...`) and opens your default browser so you can approve the node. Pass `--no-browser` to print the URL only. Node state is saved under `%APPDATA%\llmesh\tsnet`, so subsequent runs reconnect silently.

### 3. Inspect the mesh

In another terminal while `llmesh up` is running:

```powershell
# Show all online nodes, direct vs DERP relay status, and hosted models
dotnet run --project src\LLMesh\LLMesh.csproj -- status

# Show the aggregated model catalog across the entire mesh
dotnet run --project src\LLMesh\LLMesh.csproj -- models
```

## CLI Reference

| Command | Description |
| --- | --- |
| `llmesh init` | Create a starter `config.json` in `%APPDATA%\llmesh` (use `--force` to overwrite). |
| `llmesh up` | Launch `tsnet-proxy`, handle login, run discovery, and start the `127.0.0.1:11435/v1` gateway. |
| `llmesh status` | Print a table of discovered mesh nodes, connection types (`direct` / `relay`), and hosted models. |
| `llmesh models` | Print the aggregated model catalog across the mesh. |
| `llmesh install` | Install and start LLMesh as a background service (alias for `llmesh service install`). |
| `llmesh uninstall` | Stop and remove the background service (alias for `llmesh service uninstall`). |
| `llmesh service <cmd>` | Manage the service: `install`, `uninstall`, `start`, `stop`, `status`. |

Common options: `--config <path>`, `--hostname <name>`, `--gateway-port <port>`, `--mesh-tag <tag>`, `--no-browser`, `--force`, `--system`, `--name <name>`, `-h` / `--help`.

## Running as a Background Service

By default, LLMesh installs as a **user-level background service** requiring **no admin privileges** (Windows Task Scheduler at logon, or `systemd --user` on Linux):

```powershell
# Authenticate Tailscale once interactively (recommended before installing)
llmesh up

# Install and start the user background service
llmesh install

# Inspect or control the service
llmesh service status
llmesh service stop
llmesh service start

# Remove the service
llmesh uninstall
```

Pass `--system` (in an elevated terminal) to register a **system-wide Windows Service (SCM)** or system `systemd` unit that starts at boot:

```powershell
llmesh install --system
llmesh service status --system
llmesh uninstall --system
```

Service logs are written to `%APPDATA%\llmesh\llmesh.log` (or beside your custom `--config` file). If Tailscale has not been authenticated yet when the service starts, the login URL is logged there.

## Windows Installer

Build a distributable Inno Setup GUI installer (`artifacts\installer\LLMesh-Setup-<version>-win-x64.exe`):

```powershell
# Install Inno Setup 6 once (or pass -InstallInnoSetup below)
.\scripts\setup-dev-env.ps1 -IncludeInnoSetup

# Build and package the installer
.\installer\build-installer.ps1 -Version 0.1.0

# Or run the full build + tests + installer pipeline
.\build.ps1 -Installer -Version 0.1.0
```

The installer wizard supports:
- **Per-user install** (no admin required, `%LOCALAPPDATA%\Programs\LLMesh`) or **all-users install** (`Program Files\LLMesh`).
- Adding `LLMesh` to `PATH` and creating a starter `config.json`.
- **Optional background service installation** via `llmesh service install`:
  - **User background service** (Task Scheduler at logon, no admin required).
  - **System Windows Service** (SCM at boot, shown when installing for all users).
  - Option to start the service immediately after installation.
- Cleanly stops existing LLMesh services during upgrades and uninstalls registered services during removal.

### Silent Install Example

```powershell
.\LLMesh-Setup-0.1.0-win-x64.exe /VERYSILENT /TASKS="addtopath,initconfig,service_user,service_start"
```

## Using the Local OpenAI-Compatible Gateway

Point any OpenAI-compatible client, editor, or coding agent to:

```text
Base URL: http://127.0.0.1:11435/v1
API Key:  not-required
```

### List all mesh models

```powershell
curl.exe http://127.0.0.1:11435/v1/models
```

### Stream a chat completion

```powershell
curl.exe http://127.0.0.1:11435/v1/chat/completions `
  -H "Content-Type: application/json" `
  -d '{"model":"qwen2.5-coder","stream":true,"messages":[{"role":"user","content":"Hello!"}]}'
```

When multiple nodes host the same model ID, LLMesh prefers the local node for the default route and exposes namespaced aliases such as `llama3@gpu-rig` so you can target a specific PC explicitly.

### Environment Variable Example

```powershell
$env:OPENAI_BASE_URL = "http://127.0.0.1:11435/v1"
$env:OPENAI_API_KEY  = "llmesh"
```

## Configuration (`%APPDATA%\llmesh\config.json`)

| Field | Default | Description |
| --- | --- | --- |
| `hostname` | Machine name | Name advertised on your Tailscale network and in `owned_by`. |
| `gatewayPort` | `11435` | Localhost-only OpenAI-compatible API port (`127.0.0.1`). |
| `meshPort` | `11436` | Internal port exposed on `tsnet` and bound locally on `127.0.0.1`. |
| `controlPort` | `11437` | Localhost-only port for `tsnet-proxy` `/peers` API and forward proxy. |
| `pollIntervalSeconds` | `30` | Interval for polling local backends and remote peers. |
| `meshTag` | `null` | Optional Tailscale ACL tag filter (e.g. `tag:llmesh`). If `null`, returns online peers on the same Tailscale account. |
| `sidecarPath` | `null` | Optional explicit path to `tsnet-proxy.exe`. |
| `stateDir` | `null` | Optional explicit directory for persistent `tsnet` state. |
| `backends` | LM Studio, Ollama, llama.cpp | List of local OpenAI-compatible servers (`name`, `baseUrl`, `enabled`, optional `apiKey`). |
