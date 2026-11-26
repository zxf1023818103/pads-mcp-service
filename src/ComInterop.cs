using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Reflection;
using System.Runtime.InteropServices;

namespace PadsMcp;

/// <summary>
/// Native C# COM interop layer providing:
///   - GetActiveObject(progId) via ole32!CLSIDFromProgID + oleaut32!GetActiveObject (Marshal.GetActiveObject equivalent on .NET 8)
///   - Type.GetTypeFromProgID(progId) + Activator.CreateInstance(type)
///   - Native dynamic COM late-binding + safe IDispatch InvokeMember helpers for parameterized COM properties (e.g. PositionX[4], BoardOutlineSurface[4])
///   - Scoped PadsLayoutSession / PadsDesignerSession helpers with deterministic RCW/Quit cleanup
/// </summary>
public static class ComInterop
{
    public const int UnitMetricMm = 4; // ppcbUnitMetric

    private static readonly string[] DefaultPadsRoots =
    {
        @"C:\SiemensEDA\PADSVX.2.15\SDD_HOME",
        @"C:\MentorGraphics\PADSVX.2.15\SDD_HOME"
    };

    [DllImport("ole32.dll", CharSet = CharSet.Unicode)]
    private static extern int CLSIDFromProgID(string lpszProgID, out Guid pclsid);

    [DllImport("oleaut32.dll")]
    private static extern int GetActiveObject(
        ref Guid rclsid,
        IntPtr pvReserved,
        [MarshalAs(UnmanagedType.IUnknown)] out object? ppunk);

    /// <summary>
    /// Attaches to a running COM object in the current user session's Running Object Table (ROT).
    /// Direct .NET 8 equivalent of .NET Framework's Marshal.GetActiveObject(progId).
    /// </summary>
    public static object? TryGetActiveObject(string progId, out int hr)
    {
        hr = CLSIDFromProgID(progId, out Guid clsid);
        if (hr < 0) return null;

        hr = GetActiveObject(ref clsid, IntPtr.Zero, out object? obj);
        return hr >= 0 ? obj : null;
    }

    /// <summary>
    /// Activates a COM server via Type.GetTypeFromProgID + Activator.CreateInstance.
    /// </summary>
    public static object? TryCreateFromProgId(string progId, out string? error)
    {
        error = null;
        try
        {
            EnsurePadsEnvironment();
            Type? comType = Type.GetTypeFromProgID(progId, throwOnError: false);
            if (comType == null)
            {
                error = $"ProgID '{progId}' is not registered on this machine.";
                return null;
            }
            return Activator.CreateInstance(comType);
        }
        catch (Exception ex)
        {
            error = $"CreateInstance('{progId}') failed: {ex.Message}";
            return null;
        }
    }

    /// <summary>
    /// Ensures Siemens PADS VX environment variables are present before out-of-process COM creation.
    /// </summary>
    public static void EnsurePadsEnvironment()
    {
        string? sdd = Environment.GetEnvironmentVariable("SDD_HOME");
        if (string.IsNullOrWhiteSpace(sdd) || !Directory.Exists(sdd))
        {
            foreach (string candidate in DefaultPadsRoots)
            {
                if (Directory.Exists(candidate))
                {
                    sdd = candidate;
                    Environment.SetEnvironmentVariable("SDD_HOME", sdd);
                    break;
                }
            }
        }

        if (!string.IsNullOrWhiteSpace(sdd) && Directory.Exists(sdd))
        {
            string programs = Path.Combine(sdd, "Programs");
            string win32Bin = Path.Combine(sdd, @"common\win32\bin");
            string win64Bin = Path.Combine(sdd, @"common\win64\bin");
            string path = Environment.GetEnvironmentVariable("PATH") ?? "";
            var extras = new List<string>();
            foreach (string dir in new[] { programs, win64Bin, win32Bin })
            {
                if (Directory.Exists(dir) && path.IndexOf(dir, StringComparison.OrdinalIgnoreCase) < 0)
                    extras.Add(dir);
            }
            if (extras.Count > 0)
                Environment.SetEnvironmentVariable("PATH", string.Join(";", extras) + ";" + path);
        }
    }

    public static string? FindMgcScript()
    {
        EnsurePadsEnvironment();
        string? sdd = Environment.GetEnvironmentVariable("SDD_HOME");
        if (!string.IsNullOrWhiteSpace(sdd))
        {
            string p = Path.Combine(sdd, @"common\win32\bin\mgcscript.exe");
            if (File.Exists(p)) return p;
        }
        string def = @"C:\SiemensEDA\PADSVX.2.15\SDD_HOME\common\win32\bin\mgcscript.exe";
        return File.Exists(def) ? def : null;
    }

    /// <summary>
    /// Invokes a parameterized COM [propget] property (such as PositionX(4), BoardOutlineSurface(4),
    /// TopLeftX(4), ActualValue(4), RequiredValueMin(4)) reliably via IDispatch.
    /// </summary>
    public static object? GetProp(object comObj, string memberName, params object[] args)
    {
        return comObj.GetType().InvokeMember(
            memberName,
            BindingFlags.GetProperty | BindingFlags.InvokeMethod,
            binder: null,
            target: comObj,
            args: args);
    }

    public static double GetDouble(object comObj, string memberName, params object[] args)
    {
        object? val = GetProp(comObj, memberName, args);
        return val == null ? 0.0 : Convert.ToDouble(val, CultureInfo.InvariantCulture);
    }

    public static void SafeReleaseCom(object? obj)
    {
        if (obj == null) return;
        try
        {
            if (Marshal.IsComObject(obj))
                Marshal.ReleaseComObject(obj);
        }
        catch { }
    }
}

/// <summary>
/// Manages attachment to a live PADS Layout window (via GetActiveObject) or a temporary headless
/// PADS Layout instance (via Type.GetTypeFromProgID("PowerPCB.Application.131")), ensuring
/// clean doc.Saved = true + app.Quit() teardown for headless sessions without touching live windows.
/// Must be created and disposed on the dedicated ComStaDispatcher STA thread.
/// </summary>
public sealed class PadsLayoutSession : IDisposable
{
    public dynamic App { get; }
    public dynamic Doc { get; }
    public bool IsLive { get; }
    public string AttachInfo { get; }

    private bool _disposed;

    private PadsLayoutSession(dynamic app, dynamic doc, bool isLive, string attachInfo)
    {
        App = app;
        Doc = doc;
        IsLive = isLive;
        AttachInfo = attachInfo;
    }

    public static PadsLayoutSession? TryAttach(string? fallbackPcbPath, out string error)
    {
        error = "";

        // 1. Prefer live running PADS Layout via GetActiveObject("PowerPCB.Application")
        object? liveObj = ComInterop.TryGetActiveObject("PowerPCB.Application", out int hr);
        if (liveObj != null)
        {
            dynamic app = liveObj;
            try
            {
                dynamic? doc = app.ActiveDocument;
                if (doc != null)
                {
                    string name = "";
                    try { name = Convert.ToString(doc.FullName) ?? ""; } catch { }
                    return new PadsLayoutSession(app, doc, isLive: true,
                        $"Attached live via GetActiveObject('PowerPCB.Application') (doc={name})");
                }
            }
            catch (Exception ex)
            {
                ComInterop.SafeReleaseCom(liveObj);
                error = $"GetActiveObject attached but ActiveDocument failed: {ex.Message}";
            }
        }
        else
        {
            error = $"GetActiveObject('PowerPCB.Application') returned 0x{hr:X8}";
        }

        // 2. Headless fallback via Type.GetTypeFromProgID("PowerPCB.Application.131")
        if (!string.IsNullOrWhiteSpace(fallbackPcbPath))
        {
            if (!File.Exists(fallbackPcbPath))
            {
                error = $"Fallback PCB file not found: {fallbackPcbPath}";
                return null;
            }

            object? created = ComInterop.TryCreateFromProgId("PowerPCB.Application.131", out string? createErr);
            if (created == null)
                created = ComInterop.TryCreateFromProgId("PowerPCB.Application", out createErr);

            if (created == null)
            {
                error = createErr ?? "Failed to create headless PowerPCB.Application COM object.";
                return null;
            }

            dynamic app = created;
            dynamic? doc = null;
            try
            {
                app.Visible = false;
                doc = app.OpenDocumentNoLock(fallbackPcbPath);
                if (doc != null)
                {
                    return new PadsLayoutSession(app, doc, isLive: false,
                        $"Opened headless via Type.GetTypeFromProgID('PowerPCB.Application.131') on {fallbackPcbPath}");
                }
                error = $"OpenDocumentNoLock returned null for {fallbackPcbPath}";
            }
            catch (Exception ex)
            {
                error = $"Headless OpenDocumentNoLock failed: {ex.Message}";
            }

            try { if (doc != null) doc.Saved = true; } catch { }
            try { app.Quit(); } catch { }
            ComInterop.SafeReleaseCom(doc);
            ComInterop.SafeReleaseCom(created);
        }

        return null;
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;

        if (!IsLive)
        {
            try { Doc.Saved = true; } catch { }
            try { App.Quit(); } catch { }
        }

        ComInterop.SafeReleaseCom(Doc);
        ComInterop.SafeReleaseCom(App);
    }
}
