using System;
using System.Collections.Generic;
using System.IO;
using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;

namespace PowerConch.DAP;

/// <summary>
/// One line in the terminal while threads are stopped where it has no
/// prompt, a pwsh the script started, saying to run PowerShell in them from
/// the client. It shows the last of them and is cleared once they all
/// resumed. It is written to stdout when that is the terminal, else to the
/// terminal of the process, /dev/tty or CONOUT$ on Windows, when it is the
/// one the launched script runs in, a job's stdout is its connection to that
/// process. A job on Windows has a console of its own with no window, which
/// is not the script's.
/// </summary>
/// <remarks>
/// It goes on a line of its own and has no newline so it is the line the
/// cursor is on, clearing that line on resume removes it. The cursor then
/// moves back up to where it was, unless something else could have written
/// after it, where the line cleared is the empty one after that output, the
/// banner is left in the scrollback and a blank line is left where it
/// started. Moving up assumes the line it started on had nothing after the
/// cursor, a stop is at the start of a statement and output usually ends
/// with a newline.
/// </remarks>
internal static class NoPromptBanner
{
    /// <summary>The environment variable with the terminal of the launched script, see GetTerminalId, its subprocesses get it.</summary>
    public const string TerminalVariable = "POWERCONCH_DAP_TERMINAL";

    private const string ClearLine = "\r\x1b[2K";
    private const string LineUp = "\x1b[1A";

    private static readonly object s_lock = new();
    private static readonly List<(object Owner, string Text)> s_shown = [];
    private static TextWriter? s_writer;
    // /dev/tty or CONOUT$ when the banner is written there, its width is the terminal's rather than the console's.
    private static FileStream? s_tty;
    private static bool s_opened;

    public static bool IsAvailable
    {
        get
        {
            lock (s_lock)
            {
                return GetWriter() is not null;
            }
        }
    }

    /// <summary>Shows the text for the owner, the stopped thread, until it is hidden.</summary>
    public static void Show(object owner, string text)
    {
        lock (s_lock)
        {
            string prefix = s_shown.Count == 0 ? "\n" : ClearLine;
            s_shown.Add((owner, text));
            Write(prefix + Format(text));
        }
    }

    /// <summary>Hides the owner's text, others is whether anything else could have written while it was shown.</summary>
    public static void Hide(object owner, bool others)
    {
        lock (s_lock)
        {
            if (s_shown.RemoveAll(s => ReferenceEquals(s.Owner, owner)) == 0)
            {
                return;
            }
            Write(s_shown.Count > 0 ? ClearLine + Format(s_shown[^1].Text) : ClearLine + (others ? "" : LineUp));
        }
    }

    // Must be called with s_lock.
    private static TextWriter? GetWriter()
    {
        if (s_opened)
        {
            return s_writer;
        }
        s_opened = true;
        if (!Console.IsOutputRedirected)
        {
            s_writer = Console.Out;
        }
        else if (Environment.GetEnvironmentVariable(TerminalVariable) is string script && script == GetTerminalId())
        {
            try
            {
                s_tty = new FileStream(OperatingSystem.IsWindows() ? "CONOUT$" : "/dev/tty", FileMode.Open, FileAccess.Write);
                s_writer = new StreamWriter(s_tty) { AutoFlush = true };
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException or NotSupportedException)
            {
                // No terminal, like a process with no controlling terminal.
            }
        }
        return s_writer;
    }

    // Kept within the width so it does not wrap, the clear only clears the line the cursor is on.
    private static string Format(string text)
    {
        int width = s_tty is null || OperatingSystem.IsWindows() ? GetConsoleWidth() : GetTerminalWidth(s_tty.SafeFileHandle);
        if (width <= 0)
        {
            width = int.TryParse(Environment.GetEnvironmentVariable("COLUMNS"), out int columns) && columns > 0 ? columns : 80;
        }
        if (text.Length >= width)
        {
            text = text[..Math.Max(0, width - 4)] + "...";
        }
        return $"\x1b[30;43m{text}\x1b[0m";
    }

    /// <summary>
    /// The terminal of this process, null without one. On Windows its
    /// console's window, a process created with no window has a console of
    /// its own without one, on Linux its controlling terminal's device. On
    /// macOS it is not named, opening /dev/tty succeeds for the terminal a
    /// process shares with the one that started it.
    /// </summary>
    public static string? GetTerminalId()
    {
        if (OperatingSystem.IsWindows())
        {
            IntPtr window = GetConsoleWindow();
            return window == IntPtr.Zero ? null : $"console:{window.ToInt64()}";
        }
        if (OperatingSystem.IsLinux())
        {
            try
            {
                // The fields after the command name, which can have spaces, are the state, ppid, pgrp, session and tty_nr.
                string stat = File.ReadAllText("/proc/self/stat");
                string[] fields = stat[(stat.LastIndexOf(')') + 2)..].Split(' ');
                return fields.Length > 4 && fields[4] != "0" ? $"tty:{fields[4]}" : null;
            }
            catch (IOException)
            {
                return null;
            }
        }
        return "tty";
    }

    [DllImport("kernel32.dll")]
    private static extern IntPtr GetConsoleWindow();

    private static int GetConsoleWidth()
    {
        try
        {
            return Console.WindowWidth;
        }
        catch (Exception e) when (e is IOException or PlatformNotSupportedException)
        {
            return 0;
        }
    }

    // The console of a process whose stdout is not the terminal has a made up width, the terminal's is asked for.
    private static int GetTerminalWidth(SafeFileHandle handle)
    {
        int fd = (int)handle.DangerousGetHandle();
        WindowSize size;
        int result;
        if (OperatingSystem.IsMacOS())
        {
            const ulong request = 0x40087468UL;
            result = RuntimeInformation.ProcessArchitecture == Architecture.Arm64
                ? ioctl_macos_arm64(fd, request, 0, 0, 0, 0, 0, 0, out size)
                : ioctl(fd, request, out size);
        }
        else
        {
            result = ioctl(fd, 0x5413UL, out size);
        }
        return result == 0 ? size.Columns : 0;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct WindowSize
    {
        public ushort Rows;
        public ushort Columns;
        public ushort XPixels;
        public ushort YPixels;
    }

    // TIOCGWINSZ, the window size of a terminal.
    [DllImport("libc", SetLastError = true)]
    private static extern int ioctl(int fd, ulong request, out WindowSize size);

    // ioctl is variadic, on macOS arm64 those arguments are always on the stack but a P/Invoke passes the first eight
    // in registers. The unused ones fill the registers so the size is on the stack.
    [DllImport("libc", EntryPoint = "ioctl", SetLastError = true)]
    private static extern int ioctl_macos_arm64(
        int fd, ulong request, nint x2, nint x3, nint x4, nint x5, nint x6, nint x7, out WindowSize size);

    // Must be called with s_lock.
    private static void Write(string value)
    {
        try
        {
            GetWriter()?.Write(value);
            GetWriter()?.Flush();
        }
        catch (Exception e) when (e is IOException or ObjectDisposedException)
        {
            // The terminal is gone.
        }
    }
}
