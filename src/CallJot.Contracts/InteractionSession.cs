namespace CallJot.Plugins;

// A new UI session starts on each unlock. Null means the host is locked or closing.
public interface IInteractionSession
{
    int? ActiveSession { get; }
}
