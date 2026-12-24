using System.Buffers;
using System.ComponentModel;
using System.Globalization;
using System.Net.ServerSentEvents;
using System.Text;
using System.Text.Json;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.Features;
using Microsoft.AspNetCore.Http.Json;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;

namespace Ryoiki.AspNetCore;

/// <summary>Sends the items of a response one by one. Created by <see cref="ResponseStreams"/>.</summary>
[EditorBrowsable(EditorBrowsableState.Never)]
public sealed class ResponseStream<TResponse>
{
    internal ResponseStream(string contentType, Type item, Func<HttpContext, TResponse, ResponseCaching?, Task> write) =>
        (ContentType, Item, Write) = (contentType, item, write);

    internal string ContentType { get; }

    internal Type Item { get; }

    internal Func<HttpContext, TResponse, ResponseCaching?, Task> Write { get; }
}

/// <summary>The formats of a response whose items are sent one by one. Used by generated code.</summary>
[EditorBrowsable(EditorBrowsableState.Never)]
public static class ResponseStreams
{
    /// <summary>What an idle stream sends now and then, so that no proxy in between takes the connection for dead. A client ignores it.</summary>
    private static readonly TimeSpan KeepAlive = TimeSpan.FromSeconds(15);

    private static ReadOnlySpan<byte> Comment => ": keep-alive\n\n"u8;

    /// <summary>So much may wait to be sent while the next items are already there.</summary>
    private const int Buffered = 16 * 1024;

    public static ResponseStream<IAsyncEnumerable<T>> Lines<T>() => new("application/jsonl", typeof(T), (http, items, caching) =>
    {
        var options = Options(http);
        return Write(http, items, caching, "application/jsonl", idle: null, (output, item) =>
        {
            output.Write(JsonSerializer.SerializeToUtf8Bytes(item, options));
            output.Write("\n"u8);
        });
    });

    public static ResponseStream<IAsyncEnumerable<T>> Events<T>() => new("text/event-stream", typeof(T), (http, items, caching) =>
    {
        var options = Options(http);
        return Write(http, items, caching, "text/event-stream; charset=utf-8", KeepAlive, (output, item) => Event(output, item, options));
    });

    /// <summary>The same for items that say more than their data.</summary>
    public static ResponseStream<IAsyncEnumerable<SseItem<T>>> TypedEvents<T>() => new("text/event-stream", typeof(T), (http, items, caching) =>
    {
        var options = Options(http);
        return Write(http, items, caching, "text/event-stream; charset=utf-8", KeepAlive, (output, item) =>
        {
            if (item.EventType != SseParser.EventTypeDefault)
            {
                Field(output, "event", item.EventType);
            }

            if (item.EventId is not null)
            {
                Field(output, "id", item.EventId);
            }

            if (item.ReconnectionInterval is { } wait)
            {
                Field(output, "retry", ((long)wait.TotalMilliseconds).ToString(CultureInfo.InvariantCulture));
            }

            Event(output, item.Data, options);
        });
    });

    /// <summary>A text is sent as it is, like ASP.NET Core does it. Every line of it needs a field of its own.</summary>
    private static void Event<T>(IBufferWriter<byte> output, T data, JsonSerializerOptions options)
    {
        foreach (var line in data is string text ? text.ReplaceLineEndings("\n").Split('\n') : [JsonSerializer.Serialize(data, options)])
        {
            Field(output, "data", line);
        }

        output.Write("\n"u8);
    }

    private static void Field(IBufferWriter<byte> output, string name, string value) => output.Write(Encoding.UTF8.GetBytes($"{name}: {value}\n"));

    /// <summary>An item is one line, also if the host likes its JSON to be easier to read.</summary>
    private static JsonSerializerOptions Options(HttpContext http)
    {
        var options = http.RequestServices.GetRequiredService<IOptions<JsonOptions>>().Value.SerializerOptions;
        return options.WriteIndented ? new(options) { WriteIndented = false } : options;
    }

    private static async Task Write<T>(
        HttpContext http, IAsyncEnumerable<T> items, ResponseCaching? caching, string contentType, TimeSpan? idle, Action<IBufferWriter<byte>, T> write)
    {
        var gone = http.RequestAborted;
        var source = items.GetAsyncEnumerator(gone);
        var next = default(Task<bool>);
        try
        {
            // Whoever may not see anything learns that here, while there can still be another answer. But a stream of events can be silent
            // for hours, and the client wants to know that it is connected.
            next = First(source);
            var clock = http.RequestServices.GetRequiredService<TimeProvider>();
            var isSilent = idle is { } longest && !await Arrives(next, longest, clock, gone);
            if (!isSilent && (await FeatureRuntime.Run<Success>(async () => { await next; return default(Success); })).TryGetValue(out Error? error))
            {
                await FeatureEndpoints.Write<Success>(http, error);
                return;
            }

            caching?.Write(http);
            http.Response.ContentType = contentType;
            http.Features.Get<IHttpResponseBodyFeature>()?.DisableBuffering();
            if (idle is not null)
            {
                http.Response.Headers.CacheControl = "no-cache,no-store";
            }

            var output = http.Response.BodyWriter;
            if (isSilent)
            {
                output.Write(Comment);
            }

            while (true)
            {
                if (!next.IsCompletedSuccessfully || output.UnflushedBytes >= Buffered)
                {
                    await output.FlushAsync(gone);
                }

                while (idle is { } patience && !await Arrives(next, patience, clock, gone))
                {
                    output.Write(Comment);
                    await output.FlushAsync(gone);
                }

                if (!await next)
                {
                    break;
                }

                write(output, source.Current);
                next = source.MoveNextAsync().AsTask();
            }

            await output.FlushAsync(gone);
        }
        catch (OperationCanceledException) when (gone.IsCancellationRequested)
        {
            // The usual end of a stream that has none.
        }
        finally
        {
            await End(source, next);
        }
    }

    /// <summary>An enumerator that is not made by the compiler can also throw before it returns a task.</summary>
    private static async Task<bool> First<T>(IAsyncEnumerator<T> source) => await source.MoveNextAsync();

    /// <summary>False if there is still nothing after a while. If it has failed, whoever awaits it finds out.</summary>
    private static async Task<bool> Arrives(Task next, TimeSpan patience, TimeProvider clock, CancellationToken gone)
    {
        try
        {
            await next.WaitAsync(patience, clock, gone);
            return true;
        }
        catch (Exception) when (next.IsCompleted)
        {
            return true;
        }
        catch (TimeoutException)
        {
            return false;
        }
    }

    /// <summary>
    /// An enumerator must not be disposed while it runs. The services of the request are gone after this, so one that does not listen to the
    /// token has to be waited for.
    /// </summary>
    private static async Task End<T>(IAsyncEnumerator<T> source, Task? next)
    {
        if (next is not null)
        {
            await next.ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
        }

        await source.DisposeAsync();
    }
}
