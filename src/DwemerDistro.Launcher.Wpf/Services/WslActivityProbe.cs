using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;

namespace DwemerDistro.Launcher.Wpf.Services;

/// <summary>
/// Names the Windows programs that are running wsl.exe right now, so Compact Distro can say what keeps a distro
/// awake instead of only that something did. Reads a process snapshot from Windows; nothing is opened in WSL.
/// </summary>
internal static class WslActivityProbe
{
    /// <summary>A program outside WSL that started wsl.exe (a terminal, an editor, a bridge script, a game tool).</summary>
    internal sealed record WslClient(string Program, int ProcessId, string? Path, DateTime? Started)
    {
        public string Describe()
        {
            var started = Started is { } time ? $", running since {time:MMM d HH:mm}" : string.Empty;
            var where = string.IsNullOrEmpty(Path) ? string.Empty : $" ({Path})";
            return $"{Program}{where}, process {ProcessId}{started}";
        }
    }

    // WSL's own helpers sit between wsl.exe and the program that asked for it.
    private static readonly HashSet<string> WslHelpers = new(StringComparer.OrdinalIgnoreCase)
    {
        "wsl.exe", "wslhost.exe", "wslrelay.exe", "conhost.exe", "wslservice.exe"
    };

    /// <summary>The programs running wsl.exe now, other than this launcher and its own children.</summary>
    internal static IReadOnlyList<WslClient> FindWslClients()
    {
        var processes = Snapshot();
        var launcher = Environment.ProcessId;
        var clients = new Dictionary<int, WslClient>();
        foreach (var (pid, entry) in processes)
        {
            if (!string.Equals(entry.Name, "wsl.exe", StringComparison.OrdinalIgnoreCase)) continue;
            var ancestor = entry.ParentId;
            var guard = 0;
            while (processes.TryGetValue(ancestor, out var parent) && WslHelpers.Contains(parent.Name) && guard++ < 8)
            {
                ancestor = parent.ParentId;
            }
            if (!processes.TryGetValue(ancestor, out var owner) || ancestor == launcher || clients.ContainsKey(ancestor))
            {
                continue;
            }
            if (IsLauncherChild(processes, ancestor, launcher)) continue;
            clients[ancestor] = new WslClient(owner.Name, ancestor, TryPath(ancestor), TryStart(ancestor));
        }
        return clients.Values.ToList();
    }

    private static bool IsLauncherChild(Dictionary<int, (string Name, int ParentId)> processes, int pid, int launcher)
    {
        for (var i = 0; i < 8 && processes.TryGetValue(pid, out var entry); i++)
        {
            if (entry.ParentId == launcher) return true;
            pid = entry.ParentId;
        }
        return false;
    }

    private static string? TryPath(int pid)
    {
        try { return Process.GetProcessById(pid).MainModule?.FileName; }
        catch (Exception ex) when (ex is ArgumentException or InvalidOperationException or System.ComponentModel.Win32Exception)
        {
            return null;
        }
    }

    private static DateTime? TryStart(int pid)
    {
        try { return Process.GetProcessById(pid).StartTime; }
        catch (Exception ex) when (ex is ArgumentException or InvalidOperationException or System.ComponentModel.Win32Exception)
        {
            return null;
        }
    }

    private static Dictionary<int, (string Name, int ParentId)> Snapshot()
    {
        var result = new Dictionary<int, (string, int)>();
        var handle = CreateToolhelp32Snapshot(SnapProcess, 0);
        if (handle == InvalidHandle) return result;
        try
        {
            var entry = new ProcessEntry32 { Size = (uint)Marshal.SizeOf<ProcessEntry32>() };
            if (!Process32First(handle, ref entry)) return result;
            do
            {
                result[(int)entry.ProcessId] = (Path.GetFileName(entry.ExeFile), (int)entry.ParentProcessId);
            } while (Process32Next(handle, ref entry));
        }
        finally
        {
            CloseHandle(handle);
        }
        return result;
    }

    private const uint SnapProcess = 0x00000002;
    private static readonly IntPtr InvalidHandle = new(-1);

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct ProcessEntry32
    {
        public uint Size;
        public uint Usage;
        public uint ProcessId;
        public IntPtr DefaultHeapId;
        public uint ModuleId;
        public uint Threads;
        public uint ParentProcessId;
        public int PriorityClassBase;
        public uint Flags;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 260)]
        public string ExeFile;
    }

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern IntPtr CreateToolhelp32Snapshot(uint flags, uint processId);

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern bool Process32First(IntPtr snapshot, ref ProcessEntry32 entry);

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern bool Process32Next(IntPtr snapshot, ref ProcessEntry32 entry);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool CloseHandle(IntPtr handle);
}
