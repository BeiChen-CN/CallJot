namespace CallJot.Plugins;

public interface IJobOrder
{
    void SaveOrder(IReadOnlyList<Guid> jobs);
    Guid[] LoadOrder();
}
