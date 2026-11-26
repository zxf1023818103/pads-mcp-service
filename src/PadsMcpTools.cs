using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using ModelContextProtocol.Protocol;
using ModelContextProtocol.Server;

namespace PadsMcp;

public sealed class ComponentMoveSpec
{
    public string Ref { get; set; } = "";
    public double? XMm { get; set; }
    public double? YMm { get; set; }
    public double? RotDeg { get; set; }
    public int? Layer { get; set; }
    public bool? Glued { get; set; }
}

/// <summary>
/// Official ModelContextProtocol C# SDK tool suite for PADS Layout & PADS Designer.
/// Every tool runs asynchronously on ASP.NET Core coroutines and dispatches COM/UI operations
/// through the single ComStaDispatcher queue -> unique STA thread (CoInitializeEx) -> Task Future.
/// </summary>
[McpServerToolType]
public sealed class PadsMcpTools
{
    private static readonly JsonSerializerOptions JsonOpts = new()
    {
        WriteIndented = false,
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase
    };

    private readonly ComStaDispatcher _sta;

    public PadsMcpTools(ComStaDispatcher sta)
    {
        _sta = sta;
    }

    private static CallToolResult JsonResult(bool ok, object payload)
    {
        return new CallToolResult
        {
            IsError = !ok,
            Content = new List<ContentBlock>
            {
                new TextContentBlock { Text = JsonSerializer.Serialize(payload, JsonOpts) }
            }
        };
    }

    // -------------------------------------------------------------------------
    // 1. pads_status
    // -------------------------------------------------------------------------
    [McpServerTool(Name = "pads_status")]
    [Description("Check active Windows user session, dedicated COM STA worker thread (CoInitializeEx + queue metrics), running PADS Layout / PADS Designer processes, and live COM GetActiveObject attachment status.")]
    public async Task<CallToolResult> PadsStatusAsync(CancellationToken ct = default)
    {
        var payload = await _sta.InvokeAsync(ctx =>
        {
            int curSession = Process.GetCurrentProcess().SessionId;
            uint activeSession = NativeSessionBridge.FindActiveUserSessionId();
            int ppCount = Process.GetProcessesByName("powerpcb").Length;
            int vdCount = Process.GetProcessesByName("viewdraw").Length;

            bool ppLive = false;
            string ppDoc = "";
            int ppComps = 0, ppNets = 0;
            string ppErr = "";

            object? ppObj = ComInterop.TryGetActiveObject("PowerPCB.Application", out int ppHr);
            if (ppObj != null)
            {
                try
                {
                    dynamic app = ppObj;
                    ppLive = true;
                    dynamic? doc = app.ActiveDocument;
                    if (doc != null)
                    {
                        try { ppDoc = Convert.ToString(doc.FullName) ?? ""; } catch { }
                        try { ppComps = Convert.ToInt32(doc.Components.Count); } catch { }
                        try { ppNets = Convert.ToInt32(doc.Nets.Count); } catch { }
                        ComInterop.SafeReleaseCom(doc);
                    }
                }
                catch (Exception ex) { ppErr = ex.Message; }
                finally { ComInterop.SafeReleaseCom(ppObj); }
            }
            else
            {
                ppErr = $"0x{ppHr:X8}";
            }

            bool vdLive = false;
            string vdPrj = "";
            string vdErr = "";
            object? vdObj = ComInterop.TryGetActiveObject("ViewDraw.Application", out int vdHr);
            if (vdObj != null)
            {
                try
                {
                    dynamic vd = vdObj;
                    vdLive = true;
                    dynamic? prj = vd.GetProjectData();
                    if (prj != null)
                    {
                        try { vdPrj = Convert.ToString(prj.GetProjectPath()) ?? ""; } catch { }
                        ComInterop.SafeReleaseCom(prj);
                    }
                }
                catch (Exception ex) { vdErr = ex.Message; }
                finally { ComInterop.SafeReleaseCom(vdObj); }
            }
            else
            {
                vdErr = $"0x{vdHr:X8}";
            }

            return new
            {
                ok = true,
                summary = $"Session={curSession} (active={activeSession}), STA Thread={ctx.StaThreadId} ({_sta.CoInitStatus}), PowerPCB live={ppLive} (procs={ppCount}), ViewDraw live={vdLive} (procs={vdCount})",
                processSessionId = curSession,
                activeUserSessionId = activeSession,
                staDispatcher = new
                {
                    staThreadId = ctx.StaThreadId,
                    coInitHResult = $"0x{ctx.CoInitHResult:X8}",
                    coInitStatus = _sta.CoInitStatus,
                    pendingQueueDepth = _sta.PendingQueueDepth,
                    completedJobs = _sta.CompletedJobs,
                    failedJobs = _sta.FailedJobs
                },
                powerpcbProcesses = ppCount,
                viewdrawProcesses = vdCount,
                powerpcbLive = ppLive,
                powerpcbDoc = ppDoc,
                powerpcbComponents = ppComps,
                powerpcbNets = ppNets,
                powerpcbAttachNote = ppErr,
                viewdrawLive = vdLive,
                viewdrawProject = vdPrj,
                viewdrawAttachNote = vdErr
            };
        }, ct);

        return JsonResult(true, payload);
    }

    // -------------------------------------------------------------------------
    // 2. pads_layout_get_summary
    // -------------------------------------------------------------------------
    [McpServerTool(Name = "pads_layout_get_summary")]
    [Description("Inspect the active PADS Layout PCB (or headless fallback .pcb via Type.GetTypeFromProgID) on the dedicated STA COM thread: filename, board area (mm^2), layer count, net/component/RefDes counts, view bounds, and optional component coordinates.")]
    public async Task<CallToolResult> LayoutGetSummaryAsync(
        [Description("Optional fallback .pcb path if no PADS Layout window is currently open.")] string? pcb_path = null,
        [Description("If true, return full component list with RefDes, Decal, X/Y (mm), Orientation, Layer, Glued, and RefDes label count.")] bool include_components = false,
        CancellationToken ct = default)
    {
        var (ok, payload) = await _sta.InvokeAsync<(bool, object)>(ctx =>
        {
            using var sess = PadsLayoutSession.TryAttach(pcb_path, out string err);
            if (sess == null)
                return (false, new { ok = false, summary = $"Cannot attach to PADS Layout: {err}", staThreadId = ctx.StaThreadId });

            dynamic doc = sess.Doc;
            string docName = "";
            double area = 0;
            int layerCount = 0, compCount = 0, netCount = 0, refLabelTotal = 0;
            double vLx = 0, vTy = 0, vRx = 0, vBy = 0;

            try { docName = Convert.ToString(doc.FullName) ?? ""; } catch { }
            try { area = Math.Round(ComInterop.GetDouble(doc, "BoardOutlineSurface", ComInterop.UnitMetricMm), 2); } catch { }
            try { layerCount = Convert.ToInt32(doc.LayerCount); } catch { }
            try { compCount = Convert.ToInt32(doc.Components.Count); } catch { }
            try { netCount = Convert.ToInt32(doc.Nets.Count); } catch { }

            try
            {
                dynamic? vw = doc.ActiveView;
                if (vw != null)
                {
                    vLx = Math.Round(ComInterop.GetDouble(vw, "TopLeftX", ComInterop.UnitMetricMm), 2);
                    vTy = Math.Round(ComInterop.GetDouble(vw, "TopLeftY", ComInterop.UnitMetricMm), 2);
                    vRx = Math.Round(ComInterop.GetDouble(vw, "BottomRightX", ComInterop.UnitMetricMm), 2);
                    vBy = Math.Round(ComInterop.GetDouble(vw, "BottomRightY", ComInterop.UnitMetricMm), 2);
                    ComInterop.SafeReleaseCom(vw);
                }
            }
            catch { }

            var compsList = include_components ? new List<object>(compCount) : null;
            foreach (dynamic c in doc.Components)
            {
                int lc = 0;
                try { lc = Convert.ToInt32(c.Labels.Count); } catch { }
                refLabelTotal += lc;

                if (compsList != null)
                {
                    string cName = "", cDecal = "";
                    double cx = 0, cy = 0, rot = 0;
                    int lay = 0;
                    bool glued = false;
                    try { cName = Convert.ToString(c.Name) ?? ""; } catch { }
                    try { cDecal = Convert.ToString(c.Decal) ?? ""; } catch { }
                    try { cx = Math.Round(ComInterop.GetDouble(c, "PositionX", ComInterop.UnitMetricMm), 3); } catch { }
                    try { cy = Math.Round(ComInterop.GetDouble(c, "PositionY", ComInterop.UnitMetricMm), 3); } catch { }
                    try { rot = Math.Round(Convert.ToDouble(c.Orientation, CultureInfo.InvariantCulture), 1); } catch { }
                    try { lay = Convert.ToInt32(c.Layer); } catch { }
                    try { glued = Convert.ToBoolean(c.Glued); } catch { }

                    compsList.Add(new { @ref = cName, decal = cDecal, x = cx, y = cy, rot, layer = lay, glued, labels = lc });
                }
                ComInterop.SafeReleaseCom(c);
            }

            return (true, new
            {
                ok = true,
                summary = $"Inspected {docName} (live={sess.IsLive}, comps={compCount}, nets={netCount}, refLabels={refLabelTotal}).",
                staThreadId = ctx.StaThreadId,
                live = sess.IsLive,
                attachInfo = sess.AttachInfo,
                doc = docName,
                boardAreaMm2 = area,
                layerCount,
                components = compCount,
                nets = netCount,
                refdesLabels = refLabelTotal,
                viewBoundsMm = new[] { vLx, vTy, vRx, vBy },
                items = compsList
            });
        }, ct);

        return JsonResult(ok, payload);
    }

    // -------------------------------------------------------------------------
    // 3. pads_layout_remove_refdes
    // -------------------------------------------------------------------------
    [McpServerTool(Name = "pads_layout_remove_refdes")]
    [Description("Delete Ref.Des. labels in the live open PADS Layout document (or fallback .pcb) via native dynamic COM on the STA thread, refresh the view, and optionally save.")]
    public async Task<CallToolResult> LayoutRemoveRefDesAsync(
        [Description("Optional list of RefDes names to remove (e.g. [\"C1\",\"R2\"]). Omit or empty to remove ALL component Ref.Des. labels.")] string[]? refs = null,
        [Description("If true, save the document immediately after deleting Ref.Des. labels.")] bool save = false,
        [Description("Optional fallback .pcb path if PADS Layout is not open.")] string? pcb_path = null,
        CancellationToken ct = default)
    {
        var (ok, payload) = await _sta.InvokeAsync<(bool, object)>(ctx =>
        {
            using var sess = PadsLayoutSession.TryAttach(pcb_path, out string err);
            if (sess == null)
                return (false, new { ok = false, summary = $"Cannot attach to PADS Layout: {err}", staThreadId = ctx.StaThreadId });

            HashSet<string>? filter = null;
            if (refs is { Length: > 0 })
                filter = new HashSet<string>(refs, StringComparer.OrdinalIgnoreCase);

            dynamic doc = sess.Doc;
            string docName = "";
            try { docName = Convert.ToString(doc.FullName) ?? ""; } catch { }

            int totalDeleted = 0, compsTouched = 0;
            foreach (dynamic comp in doc.Components)
            {
                string cName = "";
                try { cName = Convert.ToString(comp.Name) ?? ""; } catch { }
                if (filter == null || filter.Contains(cName))
                {
                    var toDelete = new List<object>();
                    try
                    {
                        foreach (dynamic lbl in comp.Labels)
                            toDelete.Add(lbl);
                    }
                    catch { }

                    if (toDelete.Count > 0)
                    {
                        compsTouched++;
                        foreach (dynamic lbl in toDelete)
                        {
                            try { lbl.Delete(); totalDeleted++; } catch { }
                            ComInterop.SafeReleaseCom(lbl);
                        }
                    }
                }
                ComInterop.SafeReleaseCom(comp);
            }

            try
            {
                dynamic? vw = doc.ActiveView;
                if (vw != null) { vw.Refresh(); ComInterop.SafeReleaseCom(vw); }
            }
            catch { }

            bool saved = false;
            if (save)
            {
                try { doc.Save(); saved = true; } catch { }
            }

            return (true, new
            {
                ok = true,
                summary = $"Deleted {totalDeleted} RefDes label(s) across {compsTouched} component(s) (live={sess.IsLive}, saved={saved}).",
                staThreadId = ctx.StaThreadId,
                live = sess.IsLive,
                doc = docName,
                deleted = totalDeleted,
                componentsTouched = compsTouched,
                saved
            });
        }, ct);

        return JsonResult(ok, payload);
    }

    // -------------------------------------------------------------------------
    // 4. pads_layout_move_components
    // -------------------------------------------------------------------------
    [McpServerTool(Name = "pads_layout_move_components")]
    [Description("Move, rotate, flip layer, or glue/unglue components in the live open PADS Layout document via native dynamic COM on the STA thread.")]
    public async Task<CallToolResult> LayoutMoveComponentsAsync(
        [Description("List of component transforms: ref (RefDes), optional xMm, yMm, rotDeg, layer (1=Top, 2=Bottom), glued.")] ComponentMoveSpec[] moves,
        [Description("If true, save the document after moving components.")] bool save = false,
        CancellationToken ct = default)
    {
        var (ok, payload) = await _sta.InvokeAsync<(bool, object)>(ctx =>
        {
            using var sess = PadsLayoutSession.TryAttach(null, out string err);
            if (sess == null)
                return (false, new { ok = false, summary = $"No live PADS Layout document open: {err}", staThreadId = ctx.StaThreadId });

            dynamic doc = sess.Doc;
            int moved = 0, failed = 0;
            var details = new List<object>();

            foreach (var m in moves ?? Array.Empty<ComponentMoveSpec>())
            {
                if (string.IsNullOrWhiteSpace(m.Ref)) continue;
                dynamic? comp = null;
                try { comp = doc.Components.Item(m.Ref); } catch { }
                if (comp == null)
                {
                    failed++;
                    details.Add(new { @ref = m.Ref, ok = false, error = "Component not found" });
                    continue;
                }

                try
                {
                    if (m.Glued.HasValue && !m.Glued.Value) comp.Glued = false;
                    if (m.Layer.HasValue) comp.Layer = m.Layer.Value;
                    if (m.XMm.HasValue && m.YMm.HasValue) comp.Move(m.XMm.Value, m.YMm.Value, ComInterop.UnitMetricMm);
                    if (m.RotDeg.HasValue) comp.Orientation = m.RotDeg.Value;
                    if (m.Glued.HasValue && m.Glued.Value) comp.Glued = true;
                    moved++;
                    details.Add(new { @ref = m.Ref, ok = true });
                }
                catch (Exception ex)
                {
                    failed++;
                    details.Add(new { @ref = m.Ref, ok = false, error = ex.Message });
                }
                finally
                {
                    ComInterop.SafeReleaseCom(comp);
                }
            }

            try
            {
                dynamic? vw = doc.ActiveView;
                if (vw != null) { vw.Refresh(); ComInterop.SafeReleaseCom(vw); }
            }
            catch { }

            bool saved = false;
            if (save) { try { doc.Save(); saved = true; } catch { } }

            return (failed == 0, new
            {
                ok = failed == 0,
                summary = $"Moved {moved} component(s), failed {failed} (saved={saved}).",
                staThreadId = ctx.StaThreadId,
                moved,
                failed,
                saved,
                details
            });
        }, ct);

        return JsonResult(ok, payload);
    }

    // -------------------------------------------------------------------------
    // 5. pads_layout_select
    // -------------------------------------------------------------------------
    [McpServerTool(Name = "pads_layout_select")]
    [Description("Select and optionally zoom to specific components or nets in the live open PADS Layout window via native dynamic COM.")]
    public async Task<CallToolResult> LayoutSelectAsync(
        [Description("Optional list of component RefDes names to select.")] string[]? components = null,
        [Description("Optional list of net names to select.")] string[]? nets = null,
        [Description("If true, zoom active view to selection (or full board if selection empty).")] bool zoom_selection = true,
        CancellationToken ct = default)
    {
        var (ok, payload) = await _sta.InvokeAsync<(bool, object)>(ctx =>
        {
            using var sess = PadsLayoutSession.TryAttach(null, out string err);
            if (sess == null)
                return (false, new { ok = false, summary = $"No live PADS Layout document open: {err}", staThreadId = ctx.StaThreadId });

            dynamic doc = sess.Doc;
            try { doc.SelectObjects(9999, "", false); } catch { }

            int selComps = 0, selNets = 0;
            foreach (string r in components ?? Array.Empty<string>())
            {
                try
                {
                    dynamic? c = doc.Components.Item(r);
                    if (c != null) { c.Selected = true; selComps++; ComInterop.SafeReleaseCom(c); }
                }
                catch { }
            }
            foreach (string n in nets ?? Array.Empty<string>())
            {
                try
                {
                    dynamic? net = doc.Nets.Item(n);
                    if (net != null) { net.Selected = true; selNets++; ComInterop.SafeReleaseCom(net); }
                }
                catch { }
            }

            try
            {
                dynamic? vw = doc.ActiveView;
                if (vw != null)
                {
                    if (zoom_selection)
                    {
                        if (selComps + selNets > 0) vw.SetExtentsToSelection();
                        else vw.SetExtentsToBoard();
                    }
                    vw.Refresh();
                    ComInterop.SafeReleaseCom(vw);
                }
            }
            catch { }

            return (true, new
            {
                ok = true,
                summary = $"Selected {selComps} component(s) and {selNets} net(s).",
                staThreadId = ctx.StaThreadId,
                selectedComponents = selComps,
                selectedNets = selNets
            });
        }, ct);

        return JsonResult(ok, payload);
    }

    // -------------------------------------------------------------------------
    // 6. pads_layout_save
    // -------------------------------------------------------------------------
    [McpServerTool(Name = "pads_layout_save")]
    [Description("Save the active PADS Layout document (or SaveAs to a new .pcb path), and optionally export full PADS ASCII (.asc).")]
    public async Task<CallToolResult> LayoutSaveAsync(
        [Description("Optional new .pcb path for SaveAs.")] string? save_as = null,
        [Description("Optional .asc path to export PADS ASCII database.")] string? export_asc = null,
        CancellationToken ct = default)
    {
        var (ok, payload) = await _sta.InvokeAsync<(bool, object)>(ctx =>
        {
            using var sess = PadsLayoutSession.TryAttach(null, out string err);
            if (sess == null)
                return (false, new { ok = false, summary = $"No live PADS Layout document open: {err}", staThreadId = ctx.StaThreadId });

            dynamic doc = sess.Doc;
            try
            {
                if (!string.IsNullOrWhiteSpace(save_as)) doc.SaveAs(save_as);
                else doc.Save();

                if (!string.IsNullOrWhiteSpace(export_asc))
                    doc.ExportASCII(export_asc, -1, 18, 0);

                string docName = "";
                try { docName = Convert.ToString(doc.FullName) ?? ""; } catch { }
                return (true, new
                {
                    ok = true,
                    summary = $"Saved {docName}" + (!string.IsNullOrWhiteSpace(export_asc) ? $" and exported ASCII to {export_asc}" : ""),
                    staThreadId = ctx.StaThreadId,
                    doc = docName,
                    exportAsc = export_asc
                });
            }
            catch (Exception ex)
            {
                return (false, new { ok = false, summary = $"Save/Export failed: {ex.Message}", staThreadId = ctx.StaThreadId });
            }
        }, ct);

        return JsonResult(ok, payload);
    }

    // -------------------------------------------------------------------------
    // 7. pads_layout_open
    // -------------------------------------------------------------------------
    [McpServerTool(Name = "pads_layout_open")]
    [Description("Open a .pcb file (or import a .asc file) in the live user-session PADS Layout window (attaching via GetActiveObject or launching visibly via Type.GetTypeFromProgID).")]
    public async Task<CallToolResult> LayoutOpenAsync(
        [Description("Absolute path to .pcb or .asc file to open/import.")] string path,
        [Description("If true, zoom to board extents after opening.")] bool fit_board = true,
        CancellationToken ct = default)
    {
        var (ok, payload) = await _sta.InvokeAsync<(bool, object)>(ctx =>
        {
            if (string.IsNullOrWhiteSpace(path) || !File.Exists(path))
                return (false, new { ok = false, summary = $"File not found: {path}", staThreadId = ctx.StaThreadId });

            object? appObj = ComInterop.TryGetActiveObject("PowerPCB.Application", out _);
            if (appObj == null)
            {
                appObj = ComInterop.TryCreateFromProgId("PowerPCB.Application.131", out string? createErr);
                if (appObj == null)
                    return (false, new { ok = false, summary = createErr ?? "Failed to launch PowerPCB.Application.131", staThreadId = ctx.StaThreadId });
                try { ((dynamic)appObj).Visible = true; } catch { }
            }

            dynamic app = appObj;
            dynamic? doc = null;
            try
            {
                bool isAsc = path.EndsWith(".asc", StringComparison.OrdinalIgnoreCase);
                if (isAsc)
                {
                    doc = app.ActiveDocument;
                    doc.ImportNetList(path);
                    doc = app.ActiveDocument;
                }
                else
                {
                    doc = app.OpenDocument(path);
                }

                if (fit_board && doc != null)
                {
                    try
                    {
                        dynamic? vw = doc!.ActiveView;
                        if (vw != null) { vw.SetExtentsToBoard(); vw.Refresh(); ComInterop.SafeReleaseCom(vw); }
                    }
                    catch { }
                }

                string docName = doc != null ? (Convert.ToString(doc!.FullName) ?? path) : path;
                int comps = doc != null ? Convert.ToInt32(doc!.Components.Count) : 0;
                int nets = doc != null ? Convert.ToInt32(doc!.Nets.Count) : 0;
                return (true, new
                {
                    ok = true,
                    summary = $"Opened {docName} (comps={comps}, nets={nets}).",
                    staThreadId = ctx.StaThreadId,
                    doc = docName,
                    components = comps,
                    nets
                });
            }
            catch (Exception ex)
            {
                return (false, new { ok = false, summary = $"Open/Import failed: {ex.Message}", staThreadId = ctx.StaThreadId });
            }
            finally
            {
                ComInterop.SafeReleaseCom(doc);
                ComInterop.SafeReleaseCom(appObj);
            }
        }, ct);

        return JsonResult(ok, payload);
    }

    // -------------------------------------------------------------------------
    // 8. pads_layout_run_vbs & 9. pads_designer_run_vbs (mgcscript escape hatch)
    // -------------------------------------------------------------------------
    [McpServerTool(Name = "pads_layout_run_vbs")]
    [Description("Run a custom VBScript snippet against PADS Layout via mgcscript.exe in the active user session. Pre-bound: app (PowerPCB.Application), doc (ActiveDocument), vw (ActiveView), LogMsg(str), resultJson.")]
    public async Task<CallToolResult> LayoutRunVbsAsync(
        [Description("VBScript body to execute after attaching to PowerPCB.Application.")] string code,
        [Description("Optional fallback .pcb path if PADS Layout is not open.")] string? pcb_path = null,
        [Description("Timeout in seconds (default 30, max 180).")] int timeout_sec = 30,
        CancellationToken ct = default)
    {
        return await RunVbsInternalAsync(isDesigner: false, code, pcb_path, timeout_sec, ct);
    }

    [McpServerTool(Name = "pads_designer_run_vbs")]
    [Description("Run a custom VBScript snippet against PADS Designer (ViewDraw.Application) via mgcscript.exe in the active user session. Pre-bound: Vd, LogMsg(str), resultJson.")]
    public async Task<CallToolResult> DesignerRunVbsAsync(
        [Description("VBScript body to execute after attaching to ViewDraw.Application.")] string code,
        [Description("Optional fallback .prj path if PADS Designer is not open.")] string? prj_path = null,
        [Description("Timeout in seconds (default 60, max 180).")] int timeout_sec = 60,
        CancellationToken ct = default)
    {
        return await RunVbsInternalAsync(isDesigner: true, code, prj_path, timeout_sec, ct);
    }

    private async Task<CallToolResult> RunVbsInternalAsync(
        bool isDesigner, string code, string? fallbackPath, int timeoutSec, CancellationToken ct)
    {
        int ms = Math.Clamp(timeoutSec, 5, 180) * 1000;
        var (ok, payload) = await _sta.InvokeAsync<(bool, object)>(ctx =>
        {
            string jobDir = @"C:\ProgramData\PadsMcp\jobs";
            try { Directory.CreateDirectory(jobDir); }
            catch { jobDir = Path.Combine(Path.GetTempPath(), "PadsMcpJobs"); Directory.CreateDirectory(jobDir); }

            string id = Guid.NewGuid().ToString("N");
            string vbsPath = Path.Combine(jobDir, $"job_{id}.vbs");
            string outPath = Path.Combine(jobDir, $"out_{id}.json");
            try
            {
                string qFallback = "\"" + (fallbackPath ?? "").Replace("\"", "\"\"") + "\"";
                string qOut = "\"" + outPath.Replace("\"", "\"\"") + "\"";

                var sb = new StringBuilder();
                sb.AppendLine("Option Explicit");
                sb.AppendLine("Dim gLogs : gLogs = \"\"");
                sb.AppendLine("Sub LogMsg(m) : If gLogs <> \"\" Then gLogs = gLogs & vbLf : gLogs = gLogs & CStr(m) : End Sub");
                sb.AppendLine("Function JEsc(s) : s = Replace(CStr(s), \"\\\", \"\\\\\") : s = Replace(s, \"\"\"\", \"\\\"\"\") : s = Replace(s, vbCrLf, \"\\n\") : s = Replace(s, vbLf, \"\\n\") : JEsc = s : End Function");
                sb.AppendLine("Sub WriteOut(okB, sumS, dJson)");
                sb.AppendLine("  Dim fso, ts, lit : If okB Then lit = \"true\" Else lit = \"false\"");
                sb.AppendLine("  Set fso = CreateObject(\"Scripting.FileSystemObject\")");
                sb.AppendLine($"  Set ts = fso.CreateTextFile({qOut}, True, False)");
                sb.AppendLine("  ts.Write \"{\"\"ok\"\":\" & lit & \",\"\"summary\"\":\"\"\" & JEsc(sumS) & \"\"\",\"\"logs\"\":\"\"\" & JEsc(gLogs) & \"\"\",\"\"data\"\":\" & dJson & \"}\"");
                sb.AppendLine("  ts.Close");
                sb.AppendLine("End Sub");
                sb.AppendLine("Sub RunJob()");
                if (!isDesigner)
                {
                    sb.AppendLine("  Dim app, doc, vw, isLive, resultJson, ec, ed : Set app = Nothing : Set doc = Nothing : isLive = False : resultJson = \"null\"");
                    sb.AppendLine("  On Error Resume Next : Err.Clear : Set app = GetObject(, \"PowerPCB.Application\") : ec = Err.Number : On Error GoTo 0");
                    sb.AppendLine("  If ec = 0 And Not (app Is Nothing) Then");
                    sb.AppendLine("    On Error Resume Next : Set doc = app.ActiveDocument : ec = Err.Number : On Error GoTo 0");
                    sb.AppendLine("    If ec = 0 And Not (doc Is Nothing) Then isLive = True");
                    sb.AppendLine("  End If");
                    sb.AppendLine($"  If Not isLive And {qFallback} <> \"\" Then");
                    sb.AppendLine("    On Error Resume Next : Set app = CreateObject(\"PowerPCB.Application.131\") : If Not (app Is Nothing) Then app.Visible = False : Set doc = app.OpenDocumentNoLock(" + qFallback + ") : On Error GoTo 0");
                    sb.AppendLine("  End If");
                    sb.AppendLine("  If doc Is Nothing Then WriteOut False, \"Cannot attach to PADS Layout.\", \"null\" : Exit Sub");
                    sb.AppendLine("  On Error Resume Next : Set vw = doc.ActiveView : Err.Clear");
                    sb.AppendLine(code);
                    sb.AppendLine("  ec = Err.Number : ed = Err.Description : On Error GoTo 0");
                    sb.AppendLine("  If Not isLive Then On Error Resume Next : doc.Saved = True : app.Quit : On Error GoTo 0");
                    sb.AppendLine("  If ec = 0 Then WriteOut True, \"VBS executed on PADS Layout.\", resultJson Else WriteOut False, \"VBS error 0x\" & Hex(ec) & \": \" & ed, resultJson");
                }
                else
                {
                    sb.AppendLine("  Dim Vd, isLive, resultJson, ec, ed : Set Vd = Nothing : isLive = False : resultJson = \"null\"");
                    sb.AppendLine("  On Error Resume Next : Err.Clear : Set Vd = GetObject(, \"ViewDraw.Application\") : ec = Err.Number : On Error GoTo 0");
                    sb.AppendLine("  If ec = 0 And Not (Vd Is Nothing) Then isLive = True");
                    sb.AppendLine($"  If Not isLive And {qFallback} <> \"\" Then");
                    sb.AppendLine("    On Error Resume Next : Set Vd = CreateObject(\"Viewdraw.Application.131\") : If Not (Vd Is Nothing) Then Vd.SilentMode = 1 : Vd.Visible = False : Vd.OpenProject " + qFallback + " : On Error GoTo 0");
                    sb.AppendLine("  End If");
                    sb.AppendLine("  If Vd Is Nothing Then WriteOut False, \"Cannot attach to PADS Designer.\", \"null\" : Exit Sub");
                    sb.AppendLine("  On Error Resume Next : Err.Clear");
                    sb.AppendLine(code);
                    sb.AppendLine("  ec = Err.Number : ed = Err.Description : On Error GoTo 0");
                    sb.AppendLine("  If Not isLive Then On Error Resume Next : Vd.CloseProject : Vd.Quit : On Error GoTo 0");
                    sb.AppendLine("  If ec = 0 Then WriteOut True, \"VBS executed on PADS Designer.\", resultJson Else WriteOut False, \"VBS error 0x\" & Hex(ec) & \": \" & ed, resultJson");
                }
                sb.AppendLine("End Sub");
                sb.AppendLine("RunJob()");

                File.WriteAllText(vbsPath, sb.ToString(), Encoding.ASCII);

                string? mgc = ComInterop.FindMgcScript();
                string exe = mgc ?? @"C:\Windows\SysWOW64\cscript.exe";
                string args = mgc != null ? $"\"{vbsPath}\"" : $"//NoLogo //B \"{vbsPath}\"";

                var psi = new ProcessStartInfo(exe, args)
                {
                    WorkingDirectory = jobDir,
                    UseShellExecute = false,
                    CreateNoWindow = true
                };
                using var p = Process.Start(psi);
                if (p == null)
                    return (false, new { ok = false, summary = $"Failed to start {exe}" });

                if (!p.WaitForExit(ms))
                {
                    try { p.Kill(entireProcessTree: true); } catch { }
                    return (false, new { ok = false, summary = $"VBS execution timed out after {timeoutSec}s." });
                }

                if (File.Exists(outPath))
                {
                    string raw = File.ReadAllText(outPath, Encoding.UTF8);
                    using var jdoc = JsonDocument.Parse(raw);
                    bool vbsOk = jdoc.RootElement.TryGetProperty("ok", out var okEl) && okEl.GetBoolean();
                    return (vbsOk, new
                    {
                        ok = vbsOk,
                        staThreadId = ctx.StaThreadId,
                        exitCode = p.ExitCode,
                        result = JsonSerializer.Deserialize<object>(raw)
                    });
                }

                return (false, new { ok = false, summary = $"VBS exited (code={p.ExitCode}) without JSON output.", staThreadId = ctx.StaThreadId });
            }
            finally
            {
                try { if (File.Exists(vbsPath)) File.Delete(vbsPath); } catch { }
                try { if (File.Exists(outPath)) File.Delete(outPath); } catch { }
            }
        }, ct);

        return JsonResult(ok, payload);
    }

    // -------------------------------------------------------------------------
    // 10. pads_capture_screenshot (Native MCP ImageContentBlock + PNG file)
    // -------------------------------------------------------------------------
    [McpServerTool(Name = "pads_capture_screenshot")]
    [Description("Capture a DPI-aware PNG screenshot of the live PADS Layout window, PADS Designer window, active modal dialog (#32770), or full user desktop in WinSta0\\Default. Saves PNG to disk and returns native MCP ImageContentBlock.")]
    public async Task<CallToolResult> CaptureScreenshotAsync(
        [Description("Target: 'layout' (default, powerpcb.exe), 'designer' (viewdraw.exe), 'dialog' (active PADS popup), or 'screen' (full desktop).")] string target = "layout",
        [Description("Optional PNG save path. Defaults to C:\\ProgramData\\PadsMcp\\captures\\pads_<target>_<timestamp>.png.")] string? output_path = null,
        [Description("Restore and bring target window to foreground before capture (default true).")] bool bring_to_front = true,
        [Description("Capture engine: 'auto' (default, PrintWindow with OpenGL CopyFromScreen fallback), 'screen', or 'printwindow'.")] string method = "auto",
        [Description("Max width in pixels to downscale 4K screenshots (default 1920, 0 = full native resolution).")] int max_width = 1920,
        [Description("If true (default), embed PNG directly as native MCP ImageContentBlock.")] bool return_image = true,
        CancellationToken ct = default)
    {
        var cap = await _sta.InvokeAsync(
            _ => InteractiveUiHelper.CaptureScreenshot(target, output_path, bring_to_front, method, max_width),
            ct);

        var meta = new
        {
            ok = cap.Ok,
            summary = cap.Summary,
            savedPath = cap.SavedPath,
            pngBytes = cap.PngBytes?.Length ?? 0,
            width = cap.Width,
            height = cap.Height,
            origWidth = cap.OrigWidth,
            origHeight = cap.OrigHeight,
            methodUsed = cap.MethodUsed,
            target = cap.Target,
            hwnd = cap.Hwnd,
            windowTitle = cap.WindowTitle,
            dialogsDetected = cap.DialogsDetected,
            staThreadId = _sta.StaThreadId
        };

        var blocks = new List<ContentBlock>
        {
            new TextContentBlock { Text = JsonSerializer.Serialize(meta, JsonOpts) }
        };

        if (cap.Ok && return_image && cap.PngBytes is { Length: > 0 })
        {
            blocks.Add(ImageContentBlock.FromBytes(cap.PngBytes, "image/png"));
        }

        return new CallToolResult
        {
            IsError = !cap.Ok,
            Content = blocks
        };
    }

    // -------------------------------------------------------------------------
    // 11. pads_read_output (UI dialogs/Output panes + dynamic COM doc.Errors + Disk logs)
    // -------------------------------------------------------------------------
    [McpServerTool(Name = "pads_read_output")]
    [Description("Read PADS Layout / PADS Designer errors, DRC violations (via native dynamic COM doc.Errors & app.StatusBarText on STA thread), live UI Output panes & modal dialogs (#32770), and recent .err/.rep/.log/LogFiles tails.")]
    public async Task<CallToolResult> ReadOutputAsync(
        [Description("Target app: 'both' (default), 'layout', or 'designer'.")] string target = "both",
        [Description("Optional project directory to scan for recent .err/.rep/.log/LogFiles files (auto-inferred from active PCB if omitted).")] string? project_dir = null,
        [Description("Optional fallback .pcb path to read doc.Errors headlessly via Type.GetTypeFromProgID if PADS Layout is not open.")] string? pcb_path = null,
        [Description("Include PADS Layout COM doc.Errors DRC list & app.StatusBarText (default true).")] bool include_drc_errors = true,
        [Description("Scrape live Output panes, status bar, and modal error dialogs (#32770) in WinSta0\\Default (default true).")] bool include_ui_output = true,
        [Description("Read tail lines of recent .err/.rep/.log/LogFiles files on disk (default true).")] bool include_log_files = true,
        [Description("Max tail lines per pane/log file (default 80, max 500).")] int tail_lines = 80,
        [Description("Max DRC error items returned from doc.Errors (default 100).")] int max_drc_errors = 100,
        CancellationToken ct = default)
    {
        target = (target ?? "both").Trim().ToLowerInvariant();
        tail_lines = Math.Clamp(tail_lines, 10, 500);
        max_drc_errors = Math.Clamp(max_drc_errors, 1, 500);

        var payload = await _sta.InvokeAsync(ctx =>
        {
            var result = new Dictionary<string, object?>
            {
                ["ok"] = true,
                ["target"] = target,
                ["staThreadId"] = ctx.StaThreadId
            };

            string? inferredDir = project_dir;

            // 1. Live Win32 UI scraping (Modal Dialogs #32770, StatusBar, Output/Log panes)
            if (include_ui_output)
                result["ui"] = InteractiveUiHelper.InspectPadsUi(target, tail_lines);

            // 2. Native dynamic COM doc.Errors + app.StatusBarText on STA thread
            if (include_drc_errors && target is "both" or "layout")
            {
                using var sess = PadsLayoutSession.TryAttach(pcb_path, out string err);
                if (sess == null)
                {
                    result["layoutDrc"] = new { ok = false, summary = $"Cannot attach to PADS Layout for DRC read: {err}" };
                }
                else
                {
                    dynamic app = sess.App;
                    dynamic doc = sess.Doc;
                    string docName = "", statusBar = "";
                    try { docName = Convert.ToString(doc.FullName) ?? ""; } catch { }
                    try { statusBar = Convert.ToString(app.StatusBarText) ?? ""; } catch { }

                    if (string.IsNullOrWhiteSpace(inferredDir) && !string.IsNullOrWhiteSpace(docName) && File.Exists(docName))
                        inferredDir = Path.GetDirectoryName(docName);

                    int totalErr = 0, clrC = 0, connC = 0, hsC = 0, miscC = 0;
                    var errList = new List<object>();

                    try { totalErr = Convert.ToInt32(doc.Errors.Count); } catch { }
                    if (totalErr > 0)
                    {
                        foreach (dynamic errObj in doc.Errors)
                        {
                            string cat = "other";
                            try { if (Convert.ToBoolean(errObj.IsClearanceError)) { clrC++; cat = "clearance"; } } catch { }
                            try { if (Convert.ToBoolean(errObj.IsConnectivityError)) { connC++; cat = "connectivity"; } } catch { }
                            try { if (Convert.ToBoolean(errObj.IsHighSpeedError)) { hsC++; cat = "highspeed"; } } catch { }
                            try { if (Convert.ToBoolean(errObj.IsMiscError)) { miscC++; cat = "misc"; } } catch { }

                            if (errList.Count < max_drc_errors)
                            {
                                string eName = "", eDesc = "", actStr = "", reqStr = "";
                                int eLay = 0;
                                double ex = 0, ey = 0;
                                var conflicts = new List<string>();
                                try { eName = Convert.ToString(errObj.Name) ?? ""; } catch { }
                                try { eDesc = Convert.ToString(errObj.Description) ?? ""; } catch { }
                                try { eLay = Convert.ToInt32(errObj.LayerNumber); } catch { }
                                try { ex = Math.Round(ComInterop.GetDouble(errObj, "PositionX", ComInterop.UnitMetricMm), 3); } catch { }
                                try { ey = Math.Round(ComInterop.GetDouble(errObj, "PositionY", ComInterop.UnitMetricMm), 3); } catch { }
                                try
                                {
                                    if (Convert.ToBoolean(errObj.HasActualValue))
                                        actStr = Math.Round(ComInterop.GetDouble(errObj, "ActualValue", ComInterop.UnitMetricMm), 4)
                                            .ToString(CultureInfo.InvariantCulture);
                                }
                                catch { }
                                try
                                {
                                    if (Convert.ToBoolean(errObj.HasRequiredValues))
                                        reqStr = Math.Round(ComInterop.GetDouble(errObj, "RequiredValueMin", ComInterop.UnitMetricMm), 4)
                                            .ToString(CultureInfo.InvariantCulture);
                                }
                                catch { }
                                try
                                {
                                    foreach (dynamic cf in errObj.Conflicts)
                                    {
                                        string desc = Convert.ToString(cf.ConflictObjectDesc) ?? "";
                                        if (!string.IsNullOrEmpty(desc)) conflicts.Add(desc);
                                        ComInterop.SafeReleaseCom(cf);
                                    }
                                }
                                catch { }

                                errList.Add(new
                                {
                                    name = eName,
                                    category = cat,
                                    description = eDesc,
                                    layer = eLay,
                                    xMm = ex,
                                    yMm = ey,
                                    actualMm = actStr,
                                    requiredMm = reqStr,
                                    conflicts
                                });
                            }
                            ComInterop.SafeReleaseCom(errObj);
                        }
                    }

                    result["layoutDrc"] = new
                    {
                        ok = true,
                        live = sess.IsLive,
                        attachInfo = sess.AttachInfo,
                        doc = docName,
                        statusBarText = statusBar,
                        totalErrors = totalErr,
                        clearance = clrC,
                        connectivity = connC,
                        highspeed = hsC,
                        misc = miscC,
                        errors = errList,
                        summary = $"Read {totalErr} DRC error(s) from PADS Layout via native dynamic COM."
                    };
                }
            }

            // 3. Disk log / error report files (.err, .rep, .log, LogFiles\*.txt)
            if (include_log_files)
            {
                result["logFilesDir"] = inferredDir;
                result["logFiles"] = InteractiveUiHelper.CollectRecentLogFiles(inferredDir, tail_lines);
            }

            result["summary"] = "Collected PADS UI output, modal dialogs, native COM DRC errors, and disk log files.";
            return result;
        }, ct);

        return JsonResult(true, payload);
    }
}
