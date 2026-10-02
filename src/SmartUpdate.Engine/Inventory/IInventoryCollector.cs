namespace SmartUpdate.Engine.Inventory;

public interface IInventoryCollector
{
    Task<SystemInventory> CollectAsync(CancellationToken cancellationToken = default);
}
