using System;
using System.Collections.Generic;
using System.Diagnostics.Tracing;
using System.Management.Automation.Runspaces;
using System.Reflection;
using System.Runtime.CompilerServices;

namespace PowerConch.DAP;

/// <summary>
/// Calls back with each local runspace once it is opened, before it can run
/// anything, so a debug session can set its breakpoints and handle its stops.
/// </summary>
/// <remarks>
/// shortcut: PowerShell has no public event for a new runspace. Its event
/// source writes OpenRunspaceStart on the thread that opens one, listeners are
/// called there before the open carries on. The event does not say which
/// runspace it is, so each unopened one in the internal Runspace.RunspaceList
/// gets a StateChanged handler. Replace it once PowerShell has an event.
/// </remarks>
internal static class RunspaceOpenHook
{
    private const string EventSourceName = "Microsoft-PowerShell-Runspaces";

    private static readonly object s_lock = new();
    private static readonly ConditionalWeakTable<Runspace, object?> s_watched = [];
    // Runspaces that are part of the debugger, like the one of its prompt.
    private static readonly ConditionalWeakTable<Runspace, object?> s_ignored = [];
    private static Listener? s_listener;
    private static Func<IReadOnlyList<Runspace>>? s_getRunspaces;
    private static volatile Action<Runspace>? s_callback;

    public static bool IsInstalled => s_callback is not null;

    /// <summary>Never calls back with the runspace, must be called before it is opened.</summary>
    public static void Ignore(Runspace runspace) => s_ignored.AddOrUpdate(runspace, null);

    public static bool IsIgnored(Runspace runspace) => s_ignored.TryGetValue(runspace, out _);

    /// <summary>
    /// The local runspaces that are already open. Get them once installed, one
    /// that opens in between is then also called back with.
    /// </summary>
    public static IReadOnlyList<Runspace> GetOpened()
    {
        List<Runspace> opened = [];
        foreach (Runspace runspace in s_getRunspaces?.Invoke() ?? [])
        {
            if (runspace.GetType().Name == "LocalRunspace"
                && runspace.RunspaceStateInfo.State == RunspaceState.Opened
                && !IsIgnored(runspace))
            {
                opened.Add(runspace);
            }
        }
        return opened;
    }

    /// <summary>Starts calling back, returns why it cannot if the hook failed.</summary>
    public static string? Install(Action<Runspace> callback)
    {
        lock (s_lock)
        {
            try
            {
                s_getRunspaces ??= typeof(Runspace)
                    .GetProperty("RunspaceList", BindingFlags.NonPublic | BindingFlags.Static)
                    ?.GetMethod?.CreateDelegate<Func<IReadOnlyList<Runspace>>>()
                    ?? throw new MissingMethodException("Runspace.RunspaceList was not found in this PowerShell version");
                Type source = typeof(Runspace).Assembly.GetType("System.Management.Automation.Runspaces.RunspaceEventSource")
                    ?? throw new TypeLoadException("RunspaceEventSource was not found in this PowerShell version");
                RuntimeHelpers.RunClassConstructor(source.TypeHandle);
                s_callback = callback;
                s_listener ??= new Listener();
                if (!s_listener.Enabled)
                {
                    throw new NotSupportedException($"The {EventSourceName} event source was not found");
                }
                return null;
            }
            catch (Exception e)
            {
                Uninstall();
                return e.Message;
            }
        }
    }

    public static void Uninstall()
    {
        lock (s_lock)
        {
            s_callback = null;
            s_listener?.Dispose();
            s_listener = null;
        }
    }

    private static void OnOpening()
    {
        foreach (Runspace runspace in s_getRunspaces!())
        {
            if (runspace.GetType().Name == "LocalRunspace"
                && runspace.RunspaceStateInfo.State == RunspaceState.BeforeOpen
                && !IsIgnored(runspace)
                && s_watched.TryAdd(runspace, null))
            {
                runspace.StateChanged += OnStateChanged;
            }
        }
    }

    private static void OnStateChanged(object? sender, RunspaceStateEventArgs e)
    {
        if (e.RunspaceStateInfo.State != RunspaceState.Opened || sender is not Runspace runspace)
        {
            return;
        }
        runspace.StateChanged -= OnStateChanged;
        try
        {
            s_callback?.Invoke(runspace);
        }
        catch (Exception)
        {
            // Debugging the runspace must never break opening it.
        }
    }

    private sealed class Listener : EventListener
    {
        public bool Enabled { get; private set; }

        protected override void OnEventSourceCreated(EventSource eventSource)
        {
            if (eventSource.Name == EventSourceName)
            {
                EnableEvents(eventSource, EventLevel.LogAlways);
                Enabled = true;
            }
        }

        protected override void OnEventWritten(EventWrittenEventArgs eventData)
        {
            try
            {
                if (eventData.EventName == "OpenRunspaceStart")
                {
                    OnOpening();
                }
            }
            catch (Exception)
            {
                // Debugging the runspace must never break opening it.
            }
        }
    }
}
