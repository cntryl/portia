namespace Cntryl.Portia.Consumer;

[RequestRoute("consumer", "business", "*", "deposit")]
[Discriminator("consumer.business.deposit-account")]
[RequestTransport("callable")]
[RequestTransport("queue")]
public sealed record DepositAccount(Uuid Id, int Amount) : IRequest;
