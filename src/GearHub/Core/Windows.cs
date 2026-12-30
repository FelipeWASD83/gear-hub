using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using System.Threading;
using Microsoft.Win32;

namespace GearHub;

/// <summary>One running copy: a second start shows the window of the first, --quit asks the first to leave.</summary>
internal static class SingleInstance
{
    private const string MutexName = "GearHub.Instance";
    private const string ShowName = "GearHub.Show";
    private const string QuitName = "GearHub.Quit";
    private static Mutex? _mutex;

    public static bool Claim()
    {
        _mutex = new Mutex(true, MutexName, out bool created);
        return created;
    }

    public static void Release()
    {
        try { _mutex?.ReleaseMutex(); } catch (Exception) { }
    }

    public static void SignalShow() => Signal(ShowName);
    public static void SignalQuit() => Signal(QuitName);

    private static void Signal(string name)
    {
        try
        {
            using var e = EventWaitHandle.OpenExisting(name);
            e.Set();
        }
        catch (Exception) { }
    }

    /// <summary>Waits for the show and quit signals on a background thread.</summary>
    public static void Listen(Action show, Action quit)
    {
        var showEvent = new EventWaitHandle(false, EventResetMode.AutoReset, ShowName);
        var quitEvent = new EventWaitHandle(false, EventResetMode.AutoReset, QuitName);
        var t = new Thread(() =>
        {
            var handles = new WaitHandle[] { showEvent, quitEvent };
            while (true)
            {
                int i = WaitHandle.WaitAny(handles);
                if (i == 0) show();
                else { quit(); return; }
            }
        }) { IsBackground = true, Name = "single-instance" };
        t.Start();
    }

    /// <summary>True when another copy is running (for --quit).</summary>
    public static bool OtherRunning()
    {
        try
        {
            using var m = Mutex.OpenExisting(MutexName);
            return true;
        }
        catch (Exception) { return false; }
    }
}

/// <summary>
/// Starting with Windows. Two things can open the app at logon: its value in the Run key and, when the Desktop Glow setup
/// installed it, a scheduled task that runs ahead of the startup queue. The switch has to rule both. Only the installed
/// copy writes them: a build in the project folder changes with every build.
/// </summary>
internal static class Startup
{
    public const string ValueName = "GearHub";

    private static readonly StartupEntry Entry = new(
        Path.Combine(Paths.InstallDir, "GearHub.exe"),
        @"Software\Microsoft\Windows\CurrentVersion\Run",
        @"Software\Microsoft\Windows\CurrentVersion\Explorer\StartupApproved\Run",
        "Desktop Glow - Gear Hub");

    /// <summary>What Windows will really do at the next logon, not what settings.json says.</summary>
    public static bool Enabled => Entry.Enabled;

    /// <summary>The Task Manager is holding the entry back and nothing else opens the app.</summary>
    public static bool Blocked => Entry.Blocked && !Entry.Enabled;

    /// <summary>When the app opens: repeats the saved choice, without undoing what the person blocked in Windows.</summary>
    public static void Sync()
    {
        if (Paths.IsInstalledCopy) Entry.Repeat(AppSettings.Current.StartWithWindows);
    }

    /// <summary>The person flipped the switch. Returns the state Windows ended up in.</summary>
    public static bool Choose(bool on)
    {
        if (!Paths.IsInstalledCopy) return Enabled;
        AppSettings.Current.StartWithWindows = on;
        AppSettings.Save();
        Entry.Choose(on);
        return Enabled;
    }
}

/// <summary>The Run value, the Task Manager's block and the scheduled task of one program (names given, so the self-test uses throwaway ones).</summary>
internal sealed class StartupEntry(string exe, string runKey, string approvedKey, string taskName)
{
    private string Command => $"\"{exe}\" --tray";

    public bool Enabled => (RunValue && !Blocked) || TaskEnabled;

    private bool RunValue => Read(() =>
    {
        using var k = Registry.CurrentUser.OpenSubKey(runKey);
        return k?.GetValue(Startup.ValueName) is string s && s.Contains(exe, StringComparison.OrdinalIgnoreCase);
    });

    /// <summary>The person turned the entry off in the Task Manager or in Windows Settings (odd first byte).</summary>
    public bool Blocked => Read(() =>
    {
        using var k = Registry.CurrentUser.OpenSubKey(approvedKey);
        return k?.GetValue(Startup.ValueName) is byte[] { Length: > 0 } state && (state[0] & 1) == 1;
    });

    private bool TaskEnabled => Read(() => WithTask(task => (bool)task.Enabled));

    public void Choose(bool on)
    {
        Try(() =>
        {
            using var k = Registry.CurrentUser.OpenSubKey(approvedKey, true);
            k?.DeleteValue(Startup.ValueName, false);
        });
        Try(() => WriteRun(on));
        Try(() => SetTask(on));
    }

    /// <summary>"On" never lifts the Task Manager's block nor turns the task on: only the person's own choice does.</summary>
    public void Repeat(bool on)
    {
        Try(() => WriteRun(on));
        if (!on) Try(() => SetTask(false));
    }

    private void WriteRun(bool on)
    {
        using var k = Registry.CurrentUser.CreateSubKey(runKey);
        if (on) k.SetValue(Startup.ValueName, Command);
        else if (k.GetValue(Startup.ValueName) is string s && s.Contains("GearHub.exe", StringComparison.OrdinalIgnoreCase)) k.DeleteValue(Startup.ValueName, false);
    }

    // turned off, not deleted: turning the switch on again brings the early start back
    private void SetTask(bool on) => WithTask(task =>
    {
        if ((bool)task.Enabled != on) task.Enabled = on;
        return true;
    });

    /// <summary>Runs the action on the task, if it exists and opens this copy of the app; false when there is none.</summary>
    private bool WithTask(Func<dynamic, bool> action)
    {
        var type = Type.GetTypeFromProgID("Schedule.Service");
        if (type == null) return false;
        dynamic service = Activator.CreateInstance(type)!;
        try
        {
            dynamic task;
            try
            {
                service.Connect();
                task = service.GetFolder("\\").GetTask(taskName);
            }
            catch (Exception e) when (e is IOException or COMException or UnauthorizedAccessException) { return false; }
            string xml = System.Net.WebUtility.HtmlDecode((string)task.Xml);
            return xml.Contains(exe, StringComparison.OrdinalIgnoreCase) && action(task);
        }
        finally { Marshal.FinalReleaseComObject(service); }
    }

    // each step on its own: a task that refuses the change must not keep the Run value from changing
    private static void Try(Action step)
    {
        try { step(); }
        catch (Exception e) { Log.Error("startup", e); }
    }

    private static bool Read(Func<bool> state)
    {
        try { return state(); }
        catch (Exception e) { Log.Error("startup", e); return false; }
    }
}

/// <summary>
/// Process names from the Toolhelp list, never through a handle on the process: anti-cheats watch who opens their game
/// (the ilha's rule).
/// </summary>
internal static class Processes
{
    public static Dictionary<uint, string> Snapshot()
    {
        var map = new Dictionary<uint, string>();
        IntPtr snap = CreateToolhelp32Snapshot(0x2, 0);
        if (snap == new IntPtr(-1)) return map;
        try
        {
            var e = new PROCESSENTRY32W { dwSize = (uint)Marshal.SizeOf<PROCESSENTRY32W>() };
            if (!Process32FirstW(snap, ref e)) return map;
            do map[e.th32ProcessID] = e.szExeFile; while (Process32NextW(snap, ref e));
        }
        finally { CloseHandle(snap); }
        return map;
    }

    public static string? NameOf(uint pid) => Snapshot().TryGetValue(pid, out var n) ? n : null;

    public static bool Running(string exe)
    {
        foreach (var n in Snapshot().Values)
            if (string.Equals(n, exe, StringComparison.OrdinalIgnoreCase)) return true;
        return false;
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct PROCESSENTRY32W
    {
        public uint dwSize, cntUsage, th32ProcessID;
        public IntPtr th32DefaultHeapID;
        public uint th32ModuleID, cntThreads, th32ParentProcessID;
        public int pcPriClassBase;
        public uint dwFlags;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 260)] public string szExeFile;
    }

    [DllImport("kernel32.dll", SetLastError = true)] private static extern IntPtr CreateToolhelp32Snapshot(uint flags, uint pid);
    [DllImport("kernel32.dll", CharSet = CharSet.Unicode)] private static extern bool Process32FirstW(IntPtr snap, ref PROCESSENTRY32W e);
    [DllImport("kernel32.dll", CharSet = CharSet.Unicode)] private static extern bool Process32NextW(IntPtr snap, ref PROCESSENTRY32W e);
    [DllImport("kernel32.dll")] private static extern bool CloseHandle(IntPtr h);
}

/// <summary>
/// The app in the foreground, by event: SetWinEventHook(EVENT_SYSTEM_FOREGROUND) out of context (nothing injected) and
/// the name from Toolhelp. Needs a thread with a message loop (the WPF one).
/// </summary>
internal sealed class ForegroundWatcher : IDisposable
{
    private readonly WinEventDelegate _callback;
    private IntPtr _hook;
    public event Action<string>? Changed;
    public string Current { get; private set; } = "";

    public ForegroundWatcher()
    {
        _callback = OnEvent;
        _hook = SetWinEventHook(3, 3, IntPtr.Zero, _callback, 0, 0, 0);
        Fire(GetForegroundWindow());
    }

    private void OnEvent(IntPtr hook, uint ev, IntPtr hwnd, int obj, int child, uint thread, uint time) => Fire(hwnd);

    private void Fire(IntPtr hwnd)
    {
        if (hwnd == IntPtr.Zero) return;
        GetWindowThreadProcessId(hwnd, out uint pid);
        if (pid == Environment.ProcessId) return;
        string? name = Processes.NameOf(pid);
        if (string.IsNullOrEmpty(name) || name == Current) return;
        Current = name;
        Changed?.Invoke(name);
    }

    public void Dispose()
    {
        if (_hook != IntPtr.Zero) UnhookWinEvent(_hook);
        _hook = IntPtr.Zero;
    }

    private delegate void WinEventDelegate(IntPtr hook, uint ev, IntPtr hwnd, int obj, int child, uint thread, uint time);
    [DllImport("user32.dll")] private static extern IntPtr SetWinEventHook(uint min, uint max, IntPtr mod, WinEventDelegate cb, uint pid, uint tid, uint flags);
    [DllImport("user32.dll")] private static extern bool UnhookWinEvent(IntPtr hook);
    [DllImport("user32.dll")] private static extern IntPtr GetForegroundWindow();
    [DllImport("user32.dll")] private static extern uint GetWindowThreadProcessId(IntPtr hwnd, out uint pid);
}

/// <summary>The vendor apps that may share (and fight over) a device.</summary>
internal static class VendorApps
{
    public static bool Synapse => Processes.Running("RazerAppEngine.exe");
    public static bool GHub => Processes.Running("lghub_agent.exe");
    public static bool Icue => Processes.Running("iCUE.exe");
    public static bool Dsx => Processes.Running("DSX.exe");
}
