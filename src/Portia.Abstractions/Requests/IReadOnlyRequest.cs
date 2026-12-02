namespace Cntryl.Portia;

/// <summary>
/// Declares that a request only reads state. Implement alongside <see cref="IRequest"/>,
/// <see cref="IRequest{TOut}"/>, or <see cref="IStreamRequest{TOut}"/>.
/// </summary>
public interface IReadOnlyRequest;
