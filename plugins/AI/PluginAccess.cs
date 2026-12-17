namespace CallJot.Plugins;

internal readonly struct PluginAccess
{
    private readonly IInteractionSession? host;
    private readonly int? session;

    private PluginAccess(IInteractionSession? host)
    {
        this.host = host;
        session = host?.ActiveSession;
    }

    internal static PluginAccess Capture(IPluginServices services) => new(services as IInteractionSession);
    internal bool Active => session.HasValue && host?.ActiveSession == session;
}
