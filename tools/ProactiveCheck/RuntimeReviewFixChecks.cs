using System.Collections.Concurrent;
using System.Diagnostics;
using System.Net;
using System.Net.Http.Json;
using System.Reflection;
using System.Text.Json;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Mutter.Core.Configuration;
using Mutter.Core.EventHandlers;
using Mutter.Core.Interfaces;
using Mutter.Core.Models.Config;
using Mutter.Core.Models.QQOfficial;
using Mutter.Core.Services;
using Mutter.Infrastructure.Data;
using Mutter.Infrastructure.Entities;
using Mutter.Infrastructure.Services;
using Mutter.Web.Controllers;
using Mutter.Web.Models;

internal static partial class RuntimeChecks
{
    private static async Task GatewayStartupAsync()
    {
        await using var env = await TestEnvironment.CreateAsync();
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(12));
        var firstRequest = Signal();
        var times = new ConcurrentQueue<long>();
        using var tokenClient = new HttpClient(new FakeHttp
        {
            Handler = (_, _, _) =>
            {
                times.Enqueue(Stopwatch.GetTimestamp());
                firstRequest.TrySetResult();
                return Task.FromResult(times.Count switch
                {
                    1 => new HttpResponseMessage(HttpStatusCode.ServiceUnavailable),
                    2 => new HttpResponseMessage(HttpStatusCode.OK) { Content = JsonContent.Create(new { code = 100001 }) },
                    _ => new HttpResponseMessage(HttpStatusCode.OK)
                    {
                        Content = JsonContent.Create(new { access_token = "synthetic", expires_in = "7200" })
                    }
                });
            }
        });
        var settings = Options.Create(new MutterOptions { ApiBaseUrl = "https://synthetic.invalid" });
        var tokens = new AccessTokenManager(tokenClient, settings, NullLogger<AccessTokenManager>.Instance);
        var gateway = new StartupGateway();
        var builder = WebApplication.CreateSlimBuilder();
        builder.Logging.ClearProviders();
        builder.WebHost.ConfigureKestrel(o => o.Listen(IPAddress.Loopback, 0));
        builder.Services.AddControllers().AddApplicationPart(typeof(StatusController).Assembly);
        builder.Services.AddSingleton<IQqGatewayConnection>(gateway);
        builder.Services.AddSingleton<IQqBotApiService>(env.Api);
        builder.Services.AddHostedService(_ => new GatewayHostedService(tokens, gateway, env.Api,
            env.Services.GetRequiredService<MessageEventHandler>(), new FakeNotifications(),
            NullLogger<GatewayHostedService>.Instance));
        await using var app = builder.Build();
        app.MapControllers();
        await app.StartAsync(deadline.Token);

        using var panel = new HttpClient { BaseAddress = new Uri(app.Urls.Single()) };
        // Host 与实际监听端口不同，状态必须报告服务端接收请求的端口。
        panel.DefaultRequestHeaders.Host = "localhost:1234";
        await firstRequest.Task.WaitAsync(deadline.Token);
        var starting = await panel.GetFromJsonAsync<BotStatusDto>("/api/status", deadline.Token);
        Require(starting is { PanelOnline: true, IsConnected: false } && starting.WebPanelPort == panel.BaseAddress.Port,
            "status stays available during token failures and reports the bound port");
        await gateway.ConnectStarted.Task.WaitAsync(deadline.Token);
        var attempts = times.ToArray();
        Require(attempts.Length == 3 && Stopwatch.GetElapsedTime(attempts[0], attempts[1]) >= TimeSpan.FromMilliseconds(850)
            && Stopwatch.GetElapsedTime(attempts[1], attempts[2]) >= TimeSpan.FromMilliseconds(1850),
            "gateway startup reaches connect after paced HTTP and business rate-limit retries");
        Require(await tokens.GetTokenAsync(deadline.Token) == "synthetic" && times.Count == 3,
            "gateway startup keeps the token in the shared cache");
        gateway.SetReady(true);
        Require(await panel.GetFromJsonAsync<BotStatusDto>("/api/status", deadline.Token) is { PanelOnline: true, IsConnected: true },
            "gateway readiness changes independently of panel availability");
        await app.StopAsync(deadline.Token);
    }

    private static async Task GatewayTokenRetryBoundariesAsync()
    {
        var settings = Options.Create(new MutterOptions { ApiBaseUrl = "https://synthetic.invalid" });
        var http = new FakeHttp
        {
            Handler = (_, _, _) => Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
                { Content = JsonContent.Create(new { code = 100016 }) })
        };
        using var client = new HttpClient(http);
        var tokens = new AccessTokenManager(client, settings, NullLogger<AccessTokenManager>.Instance);
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        Require(await CaptureAsync(() => tokens.InitializeAsync(deadline.Token)) is InvalidOperationException ex
            && ex.Message.Contains("100016") && http.Requests.Count == 1, "invalid credentials are reported after one attempt");

        var requested = Signal();
        http.Handler = (_, _, _) =>
        {
            requested.TrySetResult();
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.ServiceUnavailable));
        };
        using var stopping = new CancellationTokenSource();
        var initialize = tokens.InitializeAsync(stopping.Token);
        await requested.Task.WaitAsync(deadline.Token);
        stopping.Cancel();
        Require(await CaptureAsync(() => initialize.WaitAsync(deadline.Token)) is OperationCanceledException
            && http.Requests.Count == 2, "stopping during backoff cancels startup without another request");
    }

    private sealed class StartupGateway : IQqGatewayConnection
    {
        public bool IsConnected { get; private set; }
        public IReadOnlyDictionary<string, long> EventCounts { get; } = new Dictionary<string, long>();
        public TaskCompletionSource ConnectStarted { get; } = Signal();
        public event EventHandler<bool>? ConnectionStateChanged;
        public event Func<QqDispatch, CancellationToken, Task>? DispatchReceived { add { } remove { } }
        public Task ConnectAsync(CancellationToken ct = default)
        {
            ConnectStarted.SetResult();
            return Task.CompletedTask;
        }
        public Task DisconnectAsync(CancellationToken ct = default)
        {
            SetReady(false);
            return Task.CompletedTask;
        }
        public void SetReady(bool ready)
        {
            IsConnected = ready;
            ConnectionStateChanged?.Invoke(this, ready);
        }
    }

    private static async Task GatewayHandoffAsync()
    {
        // 直接走真实入队和派发方法，只替换网络接入；不连接 QQ。
        using var client = new QqGatewayWebSocketClient(null!, Options.Create(new MutterOptions()), null!,
            NullLogger<QqGatewayWebSocketClient>.Instance);
        var flags = BindingFlags.NonPublic | BindingFlags.Instance;
        var dispatch = typeof(QqGatewayWebSocketClient).GetMethod("DispatchAsync", flags)!
            .CreateDelegate<Func<QqDispatch, CancellationToken, Task>>(client);
        var enqueue = typeof(QqGatewayWebSocketClient).GetMethod("HandleDispatchAsync", flags)!;
        var getSeq = typeof(QqGatewayWebSocketClient).GetMethod("GetLastSeq", flags)!;
        var firstStarted = Signal(); var releaseFirst = Signal(); var releaseSecond = Signal();
        var completed = new List<int>();
        client.DispatchReceived += async (message, token) =>
        {
            if (message.Seq == 101) { firstStarted.SetResult(); await releaseFirst.Task.WaitAsync(token); }
            if (message.Seq == 102) await releaseSecond.Task.WaitAsync(token);
            completed.Add(message.Seq);
        };
        await using var queue = new GatewayDispatchQueue(dispatch, NullLogger.Instance, capacity: 1,
            drainTimeout: TimeSpan.FromSeconds(3));
        using var oldConnection = new CancellationTokenSource();
        Task Enqueue(int seq, CancellationToken ct) => (Task)enqueue.Invoke(client,
            [new GatewayPayload { Op = GatewayOp.Dispatch, T = "GROUP_AT_MESSAGE_CREATE", S = seq,
                D = JsonSerializer.SerializeToElement(new { id = $"SYNTHETIC-{seq}" }) }, ct, queue])!;
        try
        {
            await Enqueue(101, oldConnection.Token);
            await firstStarted.Task;
            await Enqueue(102, oldConnection.Token);
            var blocked = Enqueue(103, oldConnection.Token);
            Require(!blocked.IsCompleted, "a full handoff queue must apply backpressure");
            oldConnection.Cancel();
            try { await blocked; throw new InvalidOperationException("blocked enqueue must be cancelled"); }
            catch (OperationCanceledException) { }
            Require((int?)getSeq.Invoke(client, null) == 102, "resume must not skip an event that failed to enter the queue");

            // 新连接重用队列；旧连接取消不影响已经交给处理器的事件。
            var retried = Enqueue(103, default);
            releaseFirst.SetResult();
            await retried;
            var drain = queue.DisposeAsync().AsTask();
            Require(!drain.IsCompleted, "closing must wait for accepted events before unsubscribing handlers");
            releaseSecond.SetResult();
            await drain;
            Require(completed.SequenceEqual([101, 102, 103]) && (int?)getSeq.Invoke(client, null) == 103,
                "reconnect and close must hand off every accepted event exactly once, in order");
        }
        finally { releaseFirst.TrySetResult(); releaseSecond.TrySetResult(); }

        var slowStarted = Signal(); var cancelled = Signal();
        var slow = new GatewayDispatchQueue(async (_, token) =>
        {
            slowStarted.SetResult();
            try { await Task.Delay(Timeout.Infinite, token); }
            finally { cancelled.TrySetResult(); }
        }, NullLogger.Instance, drainTimeout: TimeSpan.FromMilliseconds(50));
        await slow.EnqueueAsync(new QqDispatch("SYNTHETIC", null, 1, default), default);
        await slowStarted.Task;
        await slow.DisposeAsync();
        Require(cancelled.Task.IsCompleted, "forced shutdown must cancel an event handler after the drain deadline");
    }

    private static async Task HostShutdownAsync()
    {
        using var host = new HostBuilder().ConfigureLogging(logging => logging.ClearProviders())
            .ConfigureServices((_, services) =>
            {
                services.AddSingleton<TimeProvider>(new TestClock());
                services.AddSingleton<ConversationWorkQueue>();
                services.AddHostedService(sp => sp.GetRequiredService<ConversationWorkQueue>());
            }).Build();
        var queue = host.Services.GetRequiredService<ConversationWorkQueue>();
        var started = Signal(); var release = Signal();
        var queuedRan = false;
        queue.TryEnqueue("g:SYNTHETIC", async ct => { started.SetResult(); await release.Task.WaitAsync(ct); });
        queue.TryEnqueue("g:SYNTHETIC", ct =>
        {
            ct.ThrowIfCancellationRequested(); queuedRan = true; return Task.CompletedTask;
        });
        await host.StartAsync();
        try
        {
            await started.Task;
            host.Services.GetRequiredService<IHostApplicationLifetime>().StopApplication();
            Require(!queue.Snapshot().Accepting && queue.TryEnqueue("late", _ => Task.CompletedTask) == EnqueueResult.Rejected,
                "the real ApplicationStopping event must immediately close admission");
            release.SetResult();
            using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(3));
            await host.StopAsync(deadline.Token);
            Require(queuedRan && queue.Snapshot() is { Waiting: 0, Running: 0 }, "accepted work must drain without host cancellation");
        }
        finally { release.TrySetResult(); }
    }

    private static async Task BudgetDefaultsAsync()
    {
        Require(new AiConfig().MaxInputTokens == 24576 && new AiConfigEntity().MaxInputTokens == 24576
            && new AiConfigInputDto().MaxInputTokens == 24576, "all new configuration entry points must share the default");
        await using var env = await TestEnvironment.CreateAsync();
        using var scope = env.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        var repo = scope.ServiceProvider.GetRequiredService<IConfigRepository>();
        await repo.SaveAiConfigAsync(env.Config() with { MaxInputTokens = 16384 });
        await db.EnsureSchemaUpgradedAsync();
        Require((await repo.GetAiConfigAsync())!.MaxInputTokens == 16384, "schema upgrade must preserve an existing input budget");
        await db.AiConfigs.ExecuteDeleteAsync();
        var response = await new ConfigController(db, scope.ServiceProvider.GetRequiredService<AiSearchCapabilityStore>()).GetAiConfig();
        Require(((OkObjectResult)response.Result!).Value is AiConfigDto { MaxInputTokens: 24576 },
            "an unconfigured installation must show the new default through the real API");
    }

    private static async Task RuntimeTaskOrderingAsync()
    {
        await using var env = await TestEnvironment.CreateAsync();
        var queue = env.Services.GetRequiredService<ConversationWorkQueue>();
        var release = Signal(); var userStarted = Signal();
        for (var i = 0; i < 60; i++)
            queue.TryEnqueue($"g:SYNTHETIC-BG-{i}", ct => release.Task.WaitAsync(ct), background: true);
        queue.TryEnqueue("g:SYNTHETIC-USER", ct => { userStarted.SetResult(); return release.Task.WaitAsync(ct); });
        await queue.StartAsync(default);
        try
        {
            await userStarted.Task;
            using var scope = env.Services.CreateScope();
            var response = (OkObjectResult)await new RuntimeController(queue,
                scope.ServiceProvider.GetRequiredService<AppDbContext>(), env.Images,
                new UpstreamHealthTracker(TimeProvider.System)).Get(default);
            var tasks = JsonSerializer.SerializeToElement(response.Value).GetProperty("Queue").GetProperty("Tasks")
                .EnumerateArray().ToArray();
            Require(tasks.Length == 60 && tasks.Any(t => t.GetProperty("ConversationId").GetString() == "g:SYNTHETIC-USER")
                && tasks[0].GetProperty("State").GetString() == "running", "active tasks must be selected before limiting the list");
            Require(tasks.All(t => t.GetProperty("Steps").GetArrayLength() == 0), "polling must continue to omit task steps");
        }
        finally
        {
            release.TrySetResult();
            using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(3));
            await queue.StopAsync(deadline.Token);
        }
    }
}
