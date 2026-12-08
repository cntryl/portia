using Cntryl.Portia.Features.Orders;

namespace Cntryl.Portia.Hosting;

/// <summary>Composes the Orders Core layer for the application hosts.</summary>
public static class OrdersHostingExtensions
{
    /// <summary>Registers the features owned by this layer.</summary>
    public static PortiaBuilder AddOrdersLayer(this PortiaBuilder builder) => builder.AddOrders();
}
