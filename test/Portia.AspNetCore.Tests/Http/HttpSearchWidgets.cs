namespace Cntryl.Portia;

[RequestRoute("*", "http-binding-tests", "widgets", "search")]
[Discriminator("test.http.widgets.search")]
[RequestTransport("callable")]
sealed record HttpSearchWidgets(HttpWidgetFilter Filter) : IRequest<string>, IReadOnlyRequest;

sealed record HttpWidgetFilter(string Name, int Limit);
