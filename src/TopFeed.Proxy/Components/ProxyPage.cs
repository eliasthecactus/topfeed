using TopFeed.Proxy.Link;
using TopFeed.Proxy.Reading;
using Microsoft.AspNetCore.Components;

namespace TopFeed.Proxy.Components;

/// <summary>A page that shows what the proxy is doing and follows it.</summary>
public abstract class ProxyPage : AppPage, IDisposable
{
    [Inject] protected ProxyWorker Worker { get; set; } = default!;
    [Inject] protected ProxyConnection Connection { get; set; } = default!;
    [Inject] protected ProxyIntegrations Integrations { get; set; } = default!;

    protected override Task OnInitializedAsync()
    {
        Worker.Changed += Refresh;
        Connection.Changed += Refresh;
        Integrations.Changed += Refresh;
        return base.OnInitializedAsync();
    }

    private void Refresh() => _ = InvokeAsync(StateHasChanged);

    public void Dispose()
    {
        Worker.Changed -= Refresh;
        Connection.Changed -= Refresh;
        Integrations.Changed -= Refresh;
        GC.SuppressFinalize(this);
    }
}
