using System;
using System.ComponentModel;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;
using Microsoft.Win32.SafeHandles;

namespace PowerConch.DAP;

/// <summary>What .NET does not have for another process, its parent and command line.</summary>
internal static class ProcessInfo
{
    /// <summary>The id of the process that started it, null when it is gone or cannot be read.</summary>
    public static int? GetParentId(int id) => OperatingSystem.IsWindows() ? GetWindowsParentId(id)
        : OperatingSystem.IsMacOS() ? GetMacParentId(id)
        : GetLinuxParentId(id);

    /// <summary>The command line, empty when it cannot be read.</summary>
    public static string GetCommandLine(int id) => OperatingSystem.IsWindows() ? GetWindowsCommandLine(id)
        : OperatingSystem.IsMacOS() ? GetMacCommandLine(id)
        : GetLinuxCommandLine(id);

    private static int? GetLinuxParentId(int id)
    {
        try
        {
            // The fields after the command name, which can have spaces and brackets, are the state and ppid.
            string stat = File.ReadAllText($"/proc/{id}/stat");
            string[] fields = stat[(stat.LastIndexOf(')') + 2)..].Split(' ');
            return int.Parse(fields[1], CultureInfo.InvariantCulture);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            return null;
        }
    }

    private static string GetLinuxCommandLine(int id)
    {
        try
        {
            return File.ReadAllText($"/proc/{id}/cmdline").TrimEnd('\0').Replace('\0', ' ');
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            return "";
        }
    }

    private static int? GetMacParentId(int id)
    {
        // proc_bsdshortinfo, pid and ppid are its first fields. Unlike proc_bsdinfo it can be read for the processes of
        // other users, the login a terminal can start its shell with is root's.
        const int ProcPidShortBsdInfo = 13;
        byte[] info = new byte[64];
        return proc_pidinfo(id, ProcPidShortBsdInfo, 0, info, info.Length) == info.Length
            ? BitConverter.ToInt32(info, 4)
            : null;
    }

    private static string GetMacCommandLine(int id)
    {
        // CTL_KERN and KERN_PROCARGS2, the argument count, the path of the executable, padding and then the arguments.
        int[] name = [1, 49, id];
        nuint length = 0;
        if (sysctl(name, (uint)name.Length, null, ref length, IntPtr.Zero, 0) != 0)
        {
            return "";
        }
        byte[] data = new byte[length];
        if (sysctl(name, (uint)name.Length, data, ref length, IntPtr.Zero, 0) != 0 || length < sizeof(int))
        {
            return "";
        }

        ReadOnlySpan<byte> rest = data.AsSpan(0, (int)length);
        int count = BitConverter.ToInt32(rest);
        rest = rest[sizeof(int)..];
        int pathEnd = rest.IndexOf((byte)0);
        if (pathEnd < 0)
        {
            return "";
        }
        rest = rest[pathEnd..].TrimStart((byte)0);
        string[] args = new string[Math.Max(0, count)];
        for (int i = 0; i < args.Length; i++)
        {
            int end = rest.IndexOf((byte)0);
            args[i] = Encoding.UTF8.GetString(end < 0 ? rest : rest[..end]);
            rest = end < 0 ? [] : rest[(end + 1)..];
        }
        return string.Join(' ', args);
    }

    private static int? GetWindowsParentId(int id)
    {
        using SafeProcessHandle handle = OpenProcess(QueryLimitedInformation, false, id);
        if (handle.IsInvalid
            || NtQueryInformationProcess(handle, 0, out ProcessBasicInformation info, Marshal.SizeOf<ProcessBasicInformation>(), out _) != 0)
        {
            return null;
        }
        int parent = (int)info.InheritedFromUniqueProcessId;
        // Windows keeps the id after the parent exited, it can be a newer process by now.
        return StartedBefore(parent, id) ? parent : null;
    }

    private static bool StartedBefore(int parent, int child)
    {
        try
        {
            using Process parentProcess = Process.GetProcessById(parent);
            using Process childProcess = Process.GetProcessById(child);
            return parentProcess.StartTime <= childProcess.StartTime;
        }
        catch (Win32Exception)
        {
            // It exists but belongs to another user.
            return true;
        }
        catch (Exception e) when (e is ArgumentException or InvalidOperationException)
        {
            return false;
        }
    }

    private static string GetWindowsCommandLine(int id)
    {
        const int ProcessCommandLineInformation = 60;
        using SafeProcessHandle handle = OpenProcess(QueryLimitedInformation, false, id);
        if (handle.IsInvalid)
        {
            return "";
        }
        // Fails as there is no buffer but gives the size it needs.
        _ = NtQueryInformationProcess(handle, ProcessCommandLineInformation, IntPtr.Zero, 0, out int size);
        if (size <= 0)
        {
            return "";
        }
        IntPtr buffer = Marshal.AllocHGlobal(size);
        try
        {
            if (NtQueryInformationProcess(handle, ProcessCommandLineInformation, buffer, size, out _) != 0)
            {
                return "";
            }
            // A UNICODE_STRING, its length in bytes and a pointer to the text that is after it in the buffer.
            int bytes = (ushort)Marshal.ReadInt16(buffer);
            IntPtr text = Marshal.ReadIntPtr(buffer, IntPtr.Size);
            return bytes == 0 ? "" : Marshal.PtrToStringUni(text, bytes / sizeof(char));
        }
        finally
        {
            Marshal.FreeHGlobal(buffer);
        }
    }

    private const int QueryLimitedInformation = 0x1000;

    [StructLayout(LayoutKind.Sequential)]
    private struct ProcessBasicInformation
    {
        public IntPtr ExitStatus;
        public IntPtr PebBaseAddress;
        public IntPtr AffinityMask;
        public IntPtr BasePriority;
        public IntPtr UniqueProcessId;
        public IntPtr InheritedFromUniqueProcessId;
    }

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern SafeProcessHandle OpenProcess(int access, [MarshalAs(UnmanagedType.Bool)] bool inheritHandle, int processId);

    [DllImport("ntdll.dll")]
    private static extern int NtQueryInformationProcess(
        SafeProcessHandle process, int infoClass, out ProcessBasicInformation info, int length, out int returnLength);

    [DllImport("ntdll.dll")]
    private static extern int NtQueryInformationProcess(
        SafeProcessHandle process, int infoClass, IntPtr info, int length, out int returnLength);

    [DllImport("libproc")]
    private static extern int proc_pidinfo(int pid, int flavor, ulong arg, byte[] buffer, int bufferSize);

    [DllImport("libc", SetLastError = true)]
    private static extern int sysctl(int[] name, uint nameLength, byte[]? oldValue, ref nuint oldLength, IntPtr newValue, nuint newLength);
}
