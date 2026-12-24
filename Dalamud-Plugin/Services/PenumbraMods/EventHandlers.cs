namespace InstantEdit.Services.PenumbraMods;

/// <summary>Raises an event so that a handler that throws keeps none of the others from hearing of it. Dalamud-free.</summary>
internal static class EventHandlers
{
    /// <param name="handlers">The event; null when nothing listens.</param>
    /// <param name="call">Calls one handler with the event's arguments.</param>
    /// <param name="failed">Told of each handler that threw.</param>
    public static void Raise<T>(T? handlers, Action<T> call, Action<Exception> failed) where T : Delegate
    {
        if (handlers is null)
            return;
        foreach (var handler in handlers.GetInvocationList())
        {
            try { call((T)handler); }
            catch (Exception e) { failed(e); }
        }
    }
}
