namespace Portia.Accounts;

sealed class AccountEventSource(IDomainEventReader reader, Func<Exception, RequestError?>? translateFailure = null)
{
    internal async ValueTask<Result<T>> ObserveAsync<T>(Func<IDomainEventReader, ValueTask<T>> observe)
    {
        try
        {
            return await observe(reader).ConfigureAwait(false);
        }
        catch (Exception error) when (translateFailure?.Invoke(error) is { } failure)
        {
            return failure;
        }
        catch (TimeoutException)
        {
            return RequestError.Unavailable("Reading the account events timed out.");
        }
        catch (InvalidEventCursorException)
        {
            return RequestError.Unavailable("The selected balance projection checkpoint does not match its event source.");
        }
    }
}
