namespace Cntryl.Portia;

/// <summary>Creates a new user account over a result-bearing RPC contract.</summary>
/// <param name="Email">The user's email address.</param>
/// <param name="DisplayName">The user's display name.</param>
[RequestRoute("*", "identity", "users", "create")]
[Discriminator("test.identity.create-user")]
[RequestTransport("callable")]
public sealed record CreateUser(string Email, string DisplayName) : IRequest<Uuid>;
