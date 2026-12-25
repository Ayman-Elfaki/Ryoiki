using BlazorBlueprint.Components;
using Microsoft.AspNetCore.Components;

namespace Restaurant.Web.Components;

/// <summary>
/// A page that shows what the restaurant knows. Events and jobs finish a moment after a request, so it looks again for a
/// while after every action, and not at all when nothing is expected to change.
/// </summary>
public abstract class RestaurantPage : ComponentBase, IDisposable
{
    private static readonly TimeSpan Settling = TimeSpan.FromSeconds(20);

    private readonly CancellationTokenSource _closed = new();
    private readonly SemaphoreSlim _loading = new(1, 1);
    private DateTimeOffset _watchUntil = DateTimeOffset.UtcNow + Settling;

    [Inject]
    protected RestaurantClient Restaurant { get; set; } = null!;

    [Inject]
    protected Session Session { get; set; } = null!;

    [Inject]
    protected ToastService Toasts { get; set; } = null!;

    protected bool IsBusy { get; private set; }

    /// <summary>Why the page could not be loaded.</summary>
    protected Problem? Problem { get; set; }

    protected virtual bool IsLive => false;

    protected abstract Task Load();

    /// <summary>The time in the restaurant, which can be ahead of ours. Without a demo clock both are the same.</summary>
    protected async Task<DateTimeOffset> Now() =>
        await Restaurant.Get("/demo/clock") is { Ok: true } clock ? clock.Read<RestaurantClock>().Now : DateTimeOffset.UtcNow;

    protected override void OnInitialized()
    {
        Session.Changed += Refresh;
        _ = Watch(_closed.Token);
    }

    protected override Task OnParametersSetAsync() => Refresh();

    /// <summary>One at a time, so that an answer for the previous user never replaces one for the current user.</summary>
    protected async Task Refresh()
    {
        await _loading.WaitAsync();
        try
        {
            if (!_closed.IsCancellationRequested)
            {
                await Load();
            }
        }
        finally
        {
            _loading.Release();
        }

        StateHasChanged();
    }

    /// <summary>Sends something, says how it went and shows what changed.</summary>
    protected async Task<Reply> Do(Func<Task<Reply>> send, string done)
    {
        IsBusy = true;
        StateHasChanged();
        var reply = await send();
        IsBusy = false;
        if (reply.Problem is { } problem)
        {
            Toasts.Error(problem.Text, $"{reply.Status} {problem.Code}");
        }
        else
        {
            Toasts.Success(done, "");
        }

        _watchUntil = DateTimeOffset.UtcNow + Settling;
        await Refresh();
        return reply;
    }

    public void Dispose()
    {
        Session.Changed -= Refresh;
        _closed.Cancel();
        _closed.Dispose();
        GC.SuppressFinalize(this);
    }

    private async Task Watch(CancellationToken closed)
    {
        using var timer = new PeriodicTimer(TimeSpan.FromSeconds(1.5));
        try
        {
            while (await timer.WaitForNextTickAsync(closed))
            {
                if (IsLive || DateTimeOffset.UtcNow < _watchUntil)
                {
                    await Refresh();
                }
            }
        }
        catch (OperationCanceledException)
        {
            // The page was closed.
        }
        catch (Exception exception)
        {
            await DispatchExceptionAsync(exception);
        }
    }
}
