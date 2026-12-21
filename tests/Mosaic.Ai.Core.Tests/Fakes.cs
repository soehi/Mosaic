using System.Net.Http;
using Mosaic.Contracts;
using Mosaic.Settings.Contracts;

namespace Mosaic.Ai.Core.Tests;

internal sealed class FakeSettingsApi(IReadOnlyDictionary<string, object?> values) : ISettingsApi
{
    public Task<OperationResult<IReadOnlyList<SettingDefinition>>> ListDefinitionsAsync(CancellationToken cancellationToken = default) =>
        Task.FromResult(OperationResult<IReadOnlyList<SettingDefinition>>.Success([]));

    public Task<OperationResult<IReadOnlyDictionary<string, object?>>> GetValuesAsync(CancellationToken cancellationToken = default) =>
        Task.FromResult(OperationResult<IReadOnlyDictionary<string, object?>>.Success(values));

    public Task<OperationResult<IReadOnlyDictionary<string, OperationError>>> ProposeChangesAsync(
        IReadOnlyDictionary<string, object?> changes, CancellationToken cancellationToken = default) =>
        throw new NotSupportedException();

    public Task<OperationResult> ResetAsync(string? moduleId = null, CancellationToken cancellationToken = default) =>
        throw new NotSupportedException();

    public Task<OperationResult> ResetAsync(IReadOnlyList<string> definitionIds, CancellationToken cancellationToken = default) =>
        throw new NotSupportedException();
}

internal sealed class RecordingDiagnostics : IDiagnosticSink
{
    public List<(string CorrelationId, Exception Exception)> Reports { get; } = [];
    public void Report(string correlationId, Exception exception) => Reports.Add((correlationId, exception));
}

internal sealed class StubHandler(Func<HttpRequestMessage, string, CancellationToken, Task<HttpResponseMessage>> respond) : HttpMessageHandler
{
    public HttpRequestMessage? Request { get; private set; }
    public string? Body { get; private set; }
    public int Calls { get; private set; }

    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        Calls++;
        Request = request;
        Body = request.Content is null ? null : await request.Content.ReadAsStringAsync(cancellationToken);
        return await respond(request, Body ?? string.Empty, cancellationToken);
    }

    public static StubHandler Json(string json, System.Net.HttpStatusCode status = System.Net.HttpStatusCode.OK) =>
        new((_, _, _) => Task.FromResult(new HttpResponseMessage(status)
        {
            Content = new StringContent(json, System.Text.Encoding.UTF8, "application/json")
        }));
}
