# PADS Automation MCP Service (`pads-mcp-service`)

[![Build, Package MSI & Test](https://github.com/zxf1023818103/pads-mcp-service/actions/workflows/ci-msi.yml/badge.svg)](https://github.com/zxf1023818103/pads-mcp-service/actions/workflows/ci-msi.yml)

A native **.NET 8 (`net8.0-windows`)** Windows Service & Model Context Protocol (MCP) server for automating **Siemens PADS Layout** (`PowerPCB.Application`) and **PADS Designer** (`ViewDraw.Application`) directly from AI coding agents.

Built on the official **`ModelContextProtocol` + `ModelContextProtocol.AspNetCore` (v2.4.0)** C# SDK, a **single dedicated COM STA worker thread + FIFO message queue + `TaskCompletionSource` Futures**, native C# **`dynamic` COM automation**, and **Session 0 → `WinSta0\Default` user-session bridging**.

---

## Architecture

```text
Windows Service (Session 0, LocalSystem)
  └─ SessionSupervisorWorker
       WTSGetActiveConsoleSessionId / WTSEnumerateSessionsW
       -> WTSQueryUserToken -> DuplicateTokenEx(TokenPrimary)
       -> CreateEnvironmentBlock -> CreateProcessAsUserW(lpDesktop = "winsta0\default")
       └─ Persistent Interactive MCP Host (--mcp-host --port 18765, User Session / WinSta0\Default)
            ├─ ASP.NET Core Kestrel + ModelContextProtocol.AspNetCore 2.4.0
            │    Streamable HTTP endpoint: http://127.0.0.1:18765/mcp  (+ GET /health, optional --stdio)
            ├─ Async MCP Tool Coroutines ([McpServerTool] async Task<CallToolResult>)
            │    Enqueue delegates -> ConcurrentQueue<IStaWorkItem> -> await TaskCompletionSource<T> (Future)
            └─ Single Dedicated COM STA Thread (PadsComStaWorker)
                 ├─ Explicit CoInitializeEx(IntPtr.Zero, COINIT_APARTMENTTHREADED) / CoUninitialize()
                 ├─ MsgWaitForMultipleObjectsEx(QS_ALLINPUT) + PeekMessage/DispatchMessage COM message pump
                 ├─ Native C# dynamic + GetActiveObject (ole32/oleaut32) + Type.GetTypeFromProgID()
                 └─ DPI-aware WinSta0\Default screenshot capture (ImageContentBlock) & UI/DRC/Log reader
```

### Why this design?

1. **Solves Windows Session 0 COM ROT & Desktop Isolation**:
   PADS Layout (`powerpcb.exe`) and PADS Designer (`viewdraw.exe`) run in the interactive user session (`Session 1+`, `WinSta0\Default`). The `LocalSystem` Windows Service supervises a persistent MCP host directly inside the active user's desktop session so `GetActiveObject("PowerPCB.Application")` attaches live in milliseconds and screenshots see the real interactive window.
2. **Thread-Safe Single-STA COM Serialization**:
   ASP.NET Core handles concurrent MCP requests on thread-pool coroutines, while all COM and Win32 GUI calls are strictly serialized through a FIFO queue onto **one dedicated STA thread** initialized with `CoInitializeEx(COINIT_APARTMENTTHREADED)` and pumping Win32/COM messages to prevent cross-apartment deadlocks.
3. **Zero VBS Boilerplate for Core PCB Operations**:
   Uses native C# `dynamic` late-binding + `ole32!CLSIDFromProgID` / `oleaut32!GetActiveObject` + `Type.GetTypeFromProgID("PowerPCB.Application.131")` fallback (`OpenDocumentNoLock`, deterministic `doc.Saved = true; app.Quit()` cleanup). Parameterized COM `[propget]` members (e.g., `PositionX[4]`, `BoardOutlineSurface[4]`, `ActualValue[4]`) are safely invoked via `IDispatch`.
4. **High-DPI 4K Screenshot & Multi-Source Diagnostics**:
   Automatically handles legacy DPI-unaware PADS windows on 150%/200% 4K monitors (`GetDpiForWindow` vs `GetDpiForMonitor` + unpainted-alpha auto-crop), falls back to `CopyFromScreen` if OpenGL returns blank, and returns native MCP `ImageContentBlock` alongside PNG disk output.

---

## MCP Tools (11)

| Tool | Description |
| :--- | :--- |
| `pads_status` | Reports active user session, STA worker thread ID / `CoInitializeEx` status / queue stats, running PADS processes, and live COM `GetActiveObject` status. |
| `pads_layout_get_summary` | Reads active (or headless fallback) PCB filename, board area (`mm²`), layer count, component/net/label counts, view bounds, and optional component coordinates. |
| `pads_layout_remove_refdes` | Deletes all (or specified) component RefDes & parameter/value labels on the live PADS Layout document, refreshes viewport, and optionally saves. |
| `pads_layout_move_components` | Batch move (`xMm`, `yMm`), rotate (`rotDeg`), flip `layer` (1=Top, 2=Bottom), or `glued` lock/unlock components live. |
| `pads_layout_select` | Selects components and/or nets and optionally zooms the live viewport to the selection or board extents. |
| `pads_layout_save` | Saves active `.pcb`, `SaveAs` to a new path, and/or exports PADS ASCII (`.asc`). |
| `pads_layout_open` | Opens a `.pcb` or imports a `.asc` in the live user-session PADS Layout window. |
| `pads_layout_run_vbs` | Escape hatch to run arbitrary VBScript snippets against PADS Layout via `mgcscript.exe`. |
| `pads_designer_run_vbs` | Runs VBScript snippets against PADS Designer (`ViewDraw.Application`) via `mgcscript.exe`. |
| `pads_capture_screenshot` | DPI-aware PNG capture of `layout`, `designer`, `dialog` (`#32770`), or `screen`, returning native MCP `ImageContentBlock` + window metadata & detected modal dialogs. |
| `pads_read_output` | Aggregates Win32 + Windows UI Automation scraping (`#32770` modal dialogs, status bars, Output panes), live COM `doc.Errors` DRC details (`clearance`/`connectivity`/`highspeed`/`misc`), and recent `.err`/`.rep`/`.log`/`LogFiles` tails. |

---

## Prerequisites

- **OS**: Windows 10 / Windows 11 (x64)
- **Runtime**: [.NET 8 Desktop Runtime & ASP.NET Core Runtime (x64)](https://dotnet.microsoft.com/download/dotnet/8.0) (installed system-wide for `LocalSystem` Windows Service execution)
- **Build**: .NET 8 SDK or Visual Studio 2022+ (open `PadsMcpService.sln`)
- **EDA**: Siemens PADS VX.2.x (tested on PADS VX.2.15 Layout & Designer)

---

## Build & Install

### Option A: Windows Installer (`.msi`, Recommended — Zero Runtime Prerequisites)

Download the latest self-contained `PadsMcpService-*-win-x64.msi` from [GitHub Releases](https://github.com/zxf1023818103/pads-mcp-service/releases) or [GitHub Actions Artifacts](https://github.com/zxf1023818103/pads-mcp-service/actions/workflows/ci-msi.yml), then double-click (or install silently):

```powershell
msiexec /i PadsMcpService-2.0.1.0-win-x64.msi /qn
```

The MSI bundles **both the self-contained .NET 8 (ASP.NET Core + Desktop/WPF) runtime AND app-local Visual C++ x64 CRT runtime (`vcruntime140`, `vcruntime140_1`, `msvcp140`, `concrt140`)** — no external `.NET` or `VC++ Redistributable` installation is required on clean Windows 10/11 machines. It installs into `C:\Program Files\PadsMcpService\`, creates `C:\ProgramData\PadsMcp\{jobs,captures,logs}` with localized `Users` write permissions, registers & starts the `PadsMcpService` Windows Service (`LocalSystem`, auto-start, crash auto-restart), and supports clean MajorUpgrade & Uninstall via Windows Apps & Features.

### Option B: Build from Source & Script Install

1. **Build / Publish**:
   - **CLI (framework-dependent)**: `.\build.ps1` (outputs to `bin\publish\PadsMcpService.exe`)
   - **Build self-contained MSI locally (bundles .NET 8 + VC++ x64 CRT)**:
     ```powershell
     .\installer\build-msi.ps1
     ```
   - **Visual Studio**: Open `PadsMcpService.sln` (`Release | x64`).

2. **Install as Windows Service (One-Click Script)**:
   Double-click **`install_service.bat`** (or run `install_service.ps1` as Administrator) to deploy to `C:\ProgramData\PadsMcp\bin\`, register & start `PadsMcpService`, update `%USERPROFILE%\.gemini\config\mcp_config.json`, and verify `/health` + `pads_status`.

3. **Uninstall (Script Install)**:
   Double-click **`uninstall_service.bat`** (or run `uninstall_service.ps1` as Administrator).

---

## MCP Client Configuration

### Streamable HTTP (Windows Service mode, default)

```json
{
  "mcpServers": {
    "pads-mcp": {
      "url": "http://127.0.0.1:18765/mcp"
    }
  }
}
```

### Stdio Mode (direct launch without Windows Service)

```json
{
  "mcpServers": {
    "pads-mcp": {
      "command": "C:\\ProgramData\\PadsMcp\\bin\\PadsMcpService.exe",
      "args": ["--stdio"]
    }
  }
}
```

### Local Console Debugging

```powershell
.\bin\publish\PadsMcpService.exe --console --port 18765
```

---

## Project Layout

```text
├── .github/workflows/
│   └── ci-msi.yml               # GitHub Actions CI: publish, MCP tests, WiX v5 MSI build & install/uninstall test
├── installer/
│   ├── PadsMcpService.Installer.wixproj
│   └── Package.wxs              # WiX v5 MSI installer (ServiceInstall, ServiceConfig, localized ACLs)
├── tests/
│   ├── verify-mcp.ps1           # Streamable HTTP MCP + STA concurrency smoke tests
│   └── verify-msi.ps1           # End-to-end MSI install, service check & clean uninstall test
├── PadsMcpService.sln           # Visual Studio solution
├── PadsMcpService.csproj        # .NET 8 SDK-style project (ModelContextProtocol 2.4.0)
├── src/
│   ├── Program.cs               # Entry point (Session 0 Service / --mcp-host HTTP / --stdio)
│   ├── NativeSessionBridge.cs   # WTSQueryUserToken + CreateEnvironmentBlock + CreateProcessAsUserW supervisor
│   ├── ComStaDispatcher.cs      # Dedicated STA thread + CoInitializeEx + FIFO queue + TaskCompletionSource Futures
│   ├── ComInterop.cs            # GetActiveObject (ole32/oleaut32) + Type.GetTypeFromProgID + dynamic COM helpers
│   ├── InteractiveUiHelper.cs   # High-DPI screenshot + safe Win32/UIA scraping + disk log collector
│   └── PadsMcpTools.cs          # 11 [McpServerTool] async methods returning CallToolResult / ImageContentBlock
├── build.ps1                    # dotnet publish helper
├── install_service.bat / .ps1   # UAC-elevated Windows Service installer
└── uninstall_service.bat / .ps1 # Service uninstaller
```

## License

MIT — see [LICENSE](LICENSE).
