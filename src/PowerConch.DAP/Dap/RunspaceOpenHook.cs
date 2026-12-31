using System;
using System.Management.Automation.Runspaces;
using System.Reflection;
using System.Runtime.Loader;
using MonoMod.RuntimeDetour;

namespace PowerConch.DAP;

/// <summary>
/// Calls back with each local runspace once it is opened, before it can run
/// anything, so a debug session can set its breakpoints and handle its stops.
/// </summary>
/// <remarks>
/// shortcut: PowerShell has no public event for a new runspace, this detours
/// the private LocalRunspace.DoOpenHelper with MonoMod. Replace it once
/// PowerShell has one.
/// </remarks>
internal static class RunspaceOpenHook
{
    private static readonly object s_lock = new();
    private static Hook? s_hook;
    // Read without s_lock by the hook. Disposing the hook waits for the calls in it to end, a call that waits for the
    // lock Uninstall holds never would.
    private static volatile Action<Runspace>? s_callback;

    public static bool IsInstalled
    {
        get
        {
            lock (s_lock)
            {
                return s_callback is not null;
            }
        }
    }

    /// <summary>
    /// Whether the assembly is a copy of MonoMod other than this module's.
    /// Two copies in a process can crash it, once this module's copy hooked
    /// something another copy setting up its own hooks has been seen to end
    /// the process with SIGILL on Linux arm64, even after this one's hook was
    /// removed.
    /// </summary>
    public static bool IsOtherMonoMod(Assembly assembly)
        => assembly.GetName().Name == "MonoMod.Core"
            && AssemblyLoadContext.GetLoadContext(assembly) != AssemblyLoadContext.GetLoadContext(typeof(Hook).Assembly);

    /// <summary>Starts calling back, returns why it cannot if the hook failed.</summary>
    public static string? Install(Action<Runspace> callback)
    {
        lock (s_lock)
        {
            try
            {
                MethodInfo target = typeof(Runspace).Assembly
                    .GetType("System.Management.Automation.Runspaces.LocalRunspace")
                    ?.GetMethod("DoOpenHelper", BindingFlags.NonPublic | BindingFlags.Instance, Type.EmptyTypes)
                    ?? throw new MissingMethodException("LocalRunspace.DoOpenHelper was not found in this PowerShell version");
                s_hook ??= new Hook(target, OnDoOpenHelper);
                s_callback = callback;
                return null;
            }
            catch (Exception e)
            {
                return e.Message;
            }
        }
    }

    public static void Uninstall()
    {
        lock (s_lock)
        {
            s_callback = null;
            s_hook?.Dispose();
            s_hook = null;
        }
    }

    // The self parameter is object as LocalRunspace is internal.
    private static void OnDoOpenHelper(Action<object> orig, object self)
    {
        orig(self);

        Action<Runspace>? callback = s_callback;
        try
        {
            if (self is Runspace runspace && runspace.RunspaceStateInfo.State == RunspaceState.Opened)
            {
                callback?.Invoke(runspace);
            }
        }
        catch (Exception)
        {
            // Debugging the runspace must never break opening it.
        }
    }
}
