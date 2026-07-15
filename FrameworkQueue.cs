using System;
using System.Collections.Generic;
using Dalamud.Plugin.Services;

namespace PartyFinderReup;

/// <summary>
/// Runs actions on the game's main (framework) thread, optionally after a delay.
/// Native game functions must only be called from this thread, so anything that
/// touches the recruitment functions is queued through here.
/// </summary>
public sealed class FrameworkQueue : IDisposable
{
    private readonly IFramework framework;
    private readonly IPluginLog log;
    private readonly Queue<(Action Action, DateTime RunAt)> queue = new();
    private readonly object gate = new();

    public FrameworkQueue(IFramework framework, IPluginLog log)
    {
        this.framework = framework;
        this.log = log;
        this.framework.Update += OnUpdate;
    }

    public void Enqueue(Action action, int delayMs = 0)
    {
        lock (gate)
        {
            queue.Enqueue((action, DateTime.UtcNow.AddMilliseconds(delayMs)));
        }
    }

    public void Clear()
    {
        lock (gate)
        {
            queue.Clear();
        }
    }

    private void OnUpdate(IFramework _)
    {
        var now = DateTime.UtcNow;
        var ready = new List<Action>();

        lock (gate)
        {
            while (queue.Count > 0 && now >= queue.Peek().RunAt)
                ready.Add(queue.Dequeue().Action);
        }

        foreach (var action in ready)
        {
            try
            {
                action();
            }
            catch (Exception ex)
            {
                log.Error(ex, "Error while running a queued framework action.");
            }
        }
    }

    public void Dispose()
    {
        framework.Update -= OnUpdate;
        Clear();
    }
}
