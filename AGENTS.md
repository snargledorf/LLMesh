# AGENTS.md

Guidelines and invariants for AI agents and contributors working in the **LLMesh** repository.

## Project Overview & Repository Layout

LLMesh is a cross-platform multi-node local LLM mesh utility that exposes a single OpenAI-compatible loopback gateway (`http://127.0.0.1:11435/v1`) aggregating inference servers (LM Studio, Ollama, `llama.cpp`, etc.) across a private Tailscale network using embedded userspace networking (`tailscale.com/tsnet`).

```text
LLMesh/
├── build.ps1                     # End-to-end Windows build, test, publish, and installer script
├── config.sample.json            # Sample node configuration
├── installer/
│   ├── LLMesh.iss                # Inno Setup 6 Windows installer script
│   └── build-installer.ps1       # Sidecar + self-contained publish + ISCC wrapper
├── scripts/
│   └── setup-dev-env.ps1         # WinGet bootstrap for .NET 11 SDK, Go, and Inno Setup
├── .github/workflows/
│   ├── ci.yml                    # PR/push CI matrix (windows-latest & ubuntu-latest)
│   ├── build-release-assets.yml  # Reusable release asset builder
│   ├── canary.yml                # Versioned canary pre-releases on pushes to main
│   └── release.yml               # Tag-triggered release publisher
└── src/
    ├── tsnet-proxy/              # Go userspace Tailscale sidecar (main.go, main_test.go, build-sidecar.ps1)
    ├── LLMesh/                   # .NET 11 app (net11.0, Microsoft.NET.Sdk.Web)
    │   ├── Cli/                  # Spectre.Console.Cli commands (init, up, down, login, logout, status, models, service)
    │   ├── Config/               # JSON config store, defaults, and models
    │   ├── Discovery/            # LocalBackendPoller, PeerDiscoveryClient, ModelCatalog, hosted service
    │   ├── Hosting/              # Worker service host and FileLoggerProvider
    │   ├── Models/               # Domain models and wire DTOs + explicit mappers (Models/Dtos/)
    │   ├── Routing/              # LLMeshHostBuilder & StreamingProxyService
    │   ├── Services/             # Daemon PID store, Windows SCM & Linux systemd service managers
    │   └── Sidecar/              # SidecarProcessManager & SidecarClient
    └── LLMesh.Tests/             # xUnit test suite (net11.0)
```

---

## Git Workflow & Branching (Mandatory)

- **Never commit directly to `main`** and never force-push to `main`.
- **Always work on a dedicated branch or `git worktree`** for every task — features, bug fixes, refactors, CI updates, and documentation changes alike.
- **Branch naming convention** (aligned with repository history):
  - `feat/<topic>` — new features
  - `fix/<topic>` — bug fixes
  - `ci/<topic>` — GitHub Actions and build/release workflow changes
  - `docs/<topic>` — documentation updates
  - `refactor/<topic>` — non-functional code restructuring
  - `chore/<topic>` — maintenance, dependencies, and tooling
- **Prefer `git worktree`** when isolating work, running parallel tasks, or when the primary checkout already has uncommitted changes:
  ```powershell
  git worktree add ..\LLMesh-<topic> -b <type>/<topic> main
  ```
  Clean up finished worktrees after merge:
  ```powershell
  git worktree remove ..\LLMesh-<topic>
  ```
- **Merge via Pull Request** after CI passes on both Windows and Linux.
- **Branch side effects to be aware of**:
  - Pushes/merges to `main` automatically trigger `.github/workflows/canary.yml` and publish a new separate `canary-<run>-<sha>` pre-release.
  - Version tags matching `v[0-9]+.[0-9]+.[0-9]+*` trigger `.github/workflows/release.yml`.

---

## Build, Test & CI Parity Commands

CI runs on both **`windows-latest`** and **`ubuntu-latest`**. Keep code, file paths, and tests cross-platform unless explicitly gated behind `OperatingSystem.IsWindows()` or `OperatingSystem.IsLinux()`.

### Full Windows Build & Test
```powershell
.\build.ps1                   # Build sidecar, restore, build .NET 11 (Release), run tests
.\build.ps1 -NoInstallDeps    # Fail instead of auto-installing missing tools
```

### Go Sidecar (`src/tsnet-proxy/`)
`src/tsnet-proxy/go.mod` is the source of truth for the Go toolchain version.
```powershell
# Windows (inside src/tsnet-proxy/)
go vet ./...
go test -v ./...
.\build-sidecar.ps1
```
```bash
# Linux (matching CI, inside src/tsnet-proxy/)
go vet ./...
go test -v -race ./...
go build -ldflags "-s -w" -o tsnet-proxy .
```
When `tsnet-proxy.exe` (Windows) or `tsnet-proxy` (non-Windows) exists in `src/tsnet-proxy/`, `src/LLMesh/LLMesh.csproj` automatically copies it to output and publish directories.

### .NET 11 Solution (`src/LLMesh/LLMesh.sln`)
```powershell
dotnet restore src/LLMesh/LLMesh.sln
dotnet build src/LLMesh/LLMesh.sln -c Release --no-restore
dotnet test src/LLMesh/LLMesh.sln -c Release --no-build --verbosity normal
```

---

## Coding Style & Conventions

### C# / .NET 11
- `<Nullable>enable</Nullable>` and `<ImplicitUsings>enable</ImplicitUsings>` are enabled; keep builds warning-free.
- **Variable declarations**: Use explicit types by default; use `var` only when the type is immediately obvious from the right-hand side (e.g., `var users = new List<string>();`).
- **Constructors**: Prefer C# 12+ **Primary Constructors** for services, handlers, and DI types.
- **Resource management**: Prefer `using` / `await using` declarations over nested `using` blocks when the resource lives for the remainder of the method scope.
- **Conditionals**: Always place the body of an `if` statement on a new line. Omit curly braces for single-line bodies; use braces for multi-line bodies.
- **Architecture & separation of concerns**:
  - Keep domain/business logic in `Discovery/`, `Routing/`, and `Models/`.
  - Keep wire contracts and explicit manual mappers in `Models/Dtos/` (`DtoMappers.cs`).
  - Keep CLI presentation and option parsing in `Cli/`.
  - Keep OS/process/network infrastructure in `Services/`, `Sidecar/`, and `Hosting/`.

### Go (`src/tsnet-proxy/`)
- Format with `gofmt` and keep `go vet ./...` clean.
- Use constant-time comparisons (`crypto/subtle`) for tokens and secrets.
- Avoid data races (verified by `go test -v -race ./...` on Linux CI).

---

## Security & Networking Invariants (Do Not Regress)

- **Loopback-only listeners**: The OpenAI gateway (`11435`), inbound mesh target (`11436`), and sidecar control/proxy (`11437`) must bind strictly to `127.0.0.1` (`IPAddress.Loopback`), never `0.0.0.0`.
- **Loopback & browser-attack protections**: Preserve `LLMeshHostBuilder.UseLoopbackSecurity`:
  - Enforce loopback-only `Host` headers (`127.0.0.1`, `localhost`, `::1`, `[::1]`).
  - Reject non-loopback `Origin` headers and `Sec-Fetch-Site: cross-site`.
  - Require constant-time `X-LLMesh-Sidecar-Token` verification on inbound mesh endpoints.
  - Require `X-LLMesh-Action` on gateway control routes (`/_llmesh/auth`, `/_llmesh/login`, `/_llmesh/logout`).
  - Require `Content-Type: application/json` on inference routes (returning `415` otherwise) and strictly allow-list `/v1/chat/completions`, `/v1/completions`, and `/v1/embeddings`.
- **Sidecar authentication**:
  - Bearer token authentication on the sidecar control API.
  - Preemptive Basic `Proxy-Authorization` (`PreemptiveProxyAuthHandler`) on proxied HTTP requests.
  - `X-LLMesh-Sidecar-Token` injected by `tsnet-proxy` on inbound mesh forwards.
- **No inbound relay loops**: Inbound `/v1/*` requests on `meshPort` must resolve strictly against local models and never proxy back out to remote peers.
- **Identity & URL validation**:
  - Derive remote peer identity from Tailscale peer metadata rather than untrusted `/_llmesh/status` hostname payloads.
  - Reject remote nodes impersonating the local hostname.
  - Validate Tailscale auth URLs strictly via `SidecarProcessManager.TryValidateTailscaleAuthUrl` (`https://login.tailscale.com/a/...`).
- **Privileged execution safety**: Refuse user-configured `SidecarPath` when running privileged (Windows Service / `root`) and never resolve `tsnet-proxy` from the current working directory.
- **Secret isolation**: Keep local backend `apiKey` values strictly local; never expose them in `/_llmesh/status`, `/_llmesh/mesh`, logs, or upstream requests to remote peers.

---

## Streaming & Model Routing Invariants

- **Zero-buffer SSE streaming**:
  - Keep `FlushInterval: -1` in the Go `tsnet-proxy` reverse proxy.
  - Keep `HttpCompletionOption.ResponseHeadersRead`, `DisableBuffering()`, `AutomaticDecompression = DecompressionMethods.None`, and `Timeout = Timeout.InfiniteTimeSpan` on streaming proxy `HttpClient`s.
- **Model collision routing**:
  - Raw `model-id` prefers the local node when available (otherwise the alphabetically first online remote hostname).
  - Namespaced `model-id@hostname` aliases target that specific node and strip `@hostname` before forwarding upstream.
- **OpenRouter-compatible `/v1/models` metadata**: Preserve context length, modality, and architecture discovery (e.g., LM Studio `/api/v1/models`, Ollama metadata) and propagation across mesh discovery.

---

## Testing Guidelines & Known Pitfalls

- Add or update xUnit tests in `src/LLMesh.Tests/` and Go tests in `src/tsnet-proxy/main_test.go` for behavior changes.
- Add security regression tests in `src/LLMesh.Tests/SecurityRegressionTests.cs` for any authentication, routing, header, or validation change.
- **Spectre.Console in unit tests**: Always configure test `IAnsiConsole` instances with:
  ```csharp
  Enrichment = new ProfileEnrichment { UseDefaultEnrichers = false },
  Ansi = AnsiSupport.No,
  ColorSystem = ColorSystemSupport.NoColors
  ```
  so CI environment detection (e.g., GitHub Actions) does not break output assertions.
- **Test isolation**: Bind test Kestrel hosts to `IPAddress.Loopback, 0` (ephemeral port) and use unique temp directories cleaned up in `finally`. Never read/write real `%APPDATA%\llmesh`, `%ProgramData%\LLMesh`, or `/etc/llmesh`.
- **Ignored artifacts**: Never commit built binaries (`tsnet-proxy`, `tsnet-proxy.exe`, `*.exe`), `bin/`, `obj/`, `artifacts/`, or `tsnet-state/`.
