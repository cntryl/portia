using System;
using Cntryl.Cassie.Connection;
using Cntryl.Fitz;
using Cntryl.Portia.Testing.Xunit;
using Microsoft.Extensions.Hosting;

await using var fixture = new ConsumerFixture();
await fixture.InitializeAsync();
await using var test = await fixture.CreateTestAsync("packed-consumer");
await using var cassie = new CassieDataSource(test.Endpoints[ManagedTestEndpoints.Cassie]);
await using var connection = await cassie.OpenConnectionAsync();
await using var command = connection.CreateCommand();
command.CommandText = "SELECT 1";

if (Convert.ToInt32(await command.ExecuteScalarAsync(), System.Globalization.CultureInfo.InvariantCulture) != 1)
    throw new InvalidOperationException("Cassie did not return the expected result.");

await using var fitz = new FitzClient(new ClientConfig(new Uri(test.Endpoints[ManagedTestEndpoints.Fitz])));
await fitz.ConnectWhenReadyAsync(new ConnectWhenReadyOptions(TimeSpan.FromSeconds(15)));

Console.WriteLine("Packed xUnit fixture connected to isolated Cassie and Fitz services.");

sealed class ConsumerFixture : PortiaXunitFixture
{
    protected override IHost CreateHost(ManagedTestEndpoints endpoints) => new HostBuilder().Build();
}
