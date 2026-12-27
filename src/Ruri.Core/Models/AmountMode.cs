namespace Ruri.Core.Models;

/// <summary>How an order quantity is interpreted against existing inventory.</summary>
public enum AmountMode
{
    Default,
    Restock,
    Absolute,
}
