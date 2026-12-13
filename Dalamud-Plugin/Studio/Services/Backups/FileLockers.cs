using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Runtime.InteropServices;
using System.Text;

namespace InstantEdit.Studio.Services.Backups;

/// <summary>
/// Which programs have a file open, through the Windows Restart Manager. Used to say who held a file a clean-up
/// had to leave where it was. Dalamud-free; null whenever Windows can't tell.
/// </summary>
internal static class FileLockers
{
    /// <summary>The name given when the holder is this process: the game, through one of its plugins.</summary>
    public const string Game = "the game (a plugin such as a sync plugin)";

    /// <summary>The programs holding <paramref name="path"/>, joined by commas; null when none is found or Windows can't tell.</summary>
    public static string? Describe(string path)
    {
        if (!OperatingSystem.IsWindows())
            return null;
        uint session = 0;
        var started = false;
        try
        {
            var key = new StringBuilder(SessionKeyLength + 1);
            if (RmStartSession(out session, 0, key) != 0)
                return null;
            started = true;
            if (RmRegisterResources(session, 1, new[] { path }, 0, null, 0, null) != 0)
                return null;

            uint needed = 0, count = 0, reasons = 0;
            var result = RmGetList(session, out needed, ref count, null, ref reasons);
            if (result == 0)
                return null;   // nobody holds it
            if (result != MoreData || needed == 0)
                return null;
            var infos = new ProcessInfo[needed];
            count = needed;
            if (RmGetList(session, out needed, ref count, infos, ref reasons) != 0)
                return null;

            var names = new List<string>();
            foreach (var info in infos.Take((int)count))
            {
                var name = info.Process.ProcessId == Environment.ProcessId ? Game : NameOf(info);
                if (name.Length > 0 && !names.Contains(name, StringComparer.OrdinalIgnoreCase))
                    names.Add(name);
            }
            return names.Count == 0 ? null : string.Join(", ", names);
        }
        catch (Exception ex) when (ex is DllNotFoundException or EntryPointNotFoundException or MarshalDirectiveException or ArgumentException or InvalidOperationException)
        {
            return null;
        }
        finally
        {
            if (started)
                RmEndSession(session);
        }
    }

    private static string NameOf(ProcessInfo info)
    {
        if (!string.IsNullOrWhiteSpace(info.AppName))
            return info.AppName.Trim();
        try
        {
            using var process = Process.GetProcessById(info.Process.ProcessId);
            return process.ProcessName;
        }
        catch (Exception ex) when (ex is ArgumentException or InvalidOperationException or System.ComponentModel.Win32Exception)
        {
            return $"process {info.Process.ProcessId}";
        }
    }

    // restartmanager.h: CCH_RM_SESSION_KEY, CCH_RM_MAX_APP_NAME, CCH_RM_MAX_SVC_NAME, ERROR_MORE_DATA.
    private const int SessionKeyLength = 32;
    private const int MaxAppName = 255;
    private const int MaxServiceName = 63;
    private const int MoreData = 234;

    [StructLayout(LayoutKind.Sequential)]
    private struct UniqueProcess
    {
        public int ProcessId;
        public System.Runtime.InteropServices.ComTypes.FILETIME ProcessStartTime;
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct ProcessInfo
    {
        public UniqueProcess Process;

        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = MaxAppName + 1)]
        public string AppName;

        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = MaxServiceName + 1)]
        public string ServiceShortName;

        public int ApplicationType;
        public uint AppStatus;
        public uint TsSessionId;

        [MarshalAs(UnmanagedType.Bool)]
        public bool Restartable;
    }

    [DllImport("rstrtmgr.dll", CharSet = CharSet.Unicode)]
    private static extern int RmStartSession(out uint sessionHandle, int sessionFlags, StringBuilder sessionKey);

    [DllImport("rstrtmgr.dll")]
    private static extern int RmEndSession(uint sessionHandle);

    [DllImport("rstrtmgr.dll", CharSet = CharSet.Unicode)]
    private static extern int RmRegisterResources(uint sessionHandle, uint fileCount, string[] fileNames, uint applicationCount,
        [In] UniqueProcess[]? applications, uint serviceCount, string[]? serviceNames);

    [DllImport("rstrtmgr.dll")]
    private static extern int RmGetList(uint sessionHandle, out uint processInfoNeeded, ref uint processInfoCount,
        [In, Out] ProcessInfo[]? affectedApps, ref uint rebootReasons);
}
