using System.Collections.Generic;
using System.Linq;
using System.Management.Automation.Runspaces;
using System.Runtime.CompilerServices;
using System.Threading;

namespace PowerConch.DAP;

/// <summary>The runspaces of this process a client can attach to and the session of the one that did.</summary>
internal sealed class AttachTarget
{
    private readonly object _lock = new();
    // Weak as a target can wait for a client for as long as the process runs.
    private readonly ConditionalWeakTable<Runspace, object?> _runspaces = [];
    private DapSession? _session;

    /// <summary>Set once the client sent configurationDone, its breakpoints are set from then.</summary>
    public ManualResetEventSlim Configured { get; } = new();

    public DapSession? Session
    {
        get
        {
            lock (_lock)
            {
                return _session;
            }
        }
    }

    public void Add(Runspace runspace)
    {
        lock (_lock)
        {
            _runspaces.AddOrUpdate(runspace, null);
            _session?.OnRunspaceOpened(runspace);
        }
    }

    /// <summary>Registers the runspaces known so far with the session that attached.</summary>
    public void Attach(DapSession session)
    {
        lock (_lock)
        {
            _session = session;
            IEnumerable<Runspace> opened = _runspaces
                .Select(r => r.Key)
                .Where(r => r.RunspaceStateInfo.State == RunspaceState.Opened && !RunspaceOpenHook.IsIgnored(r))
                .OrderBy(r => r.Id);
            foreach (Runspace runspace in opened)
            {
                session.OnRunspaceOpened(runspace);
            }
        }
    }

    public void Detach(DapSession session)
    {
        lock (_lock)
        {
            if (_session == session)
            {
                _session = null;
            }
        }
    }
}
