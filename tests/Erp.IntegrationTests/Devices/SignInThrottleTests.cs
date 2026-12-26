using System.Net;
using System.Net.Http.Json;
using Erp.BuildingBlocks.Application.Tenancy;
using Erp.BuildingBlocks.Contracts.Api;
using Erp.BuildingBlocks.Domain.Time;
using Erp.IntegrationTests.Access;
using Erp.IntegrationTests.Identity;
using Erp.Kernel.Api.Identity;
using Erp.Kernel.Application.Identity;
using Erp.Kernel.Domain.Identity;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace Erp.IntegrationTests.Devices;

/// <summary>What the limit of failed sign-ins does with callers that do not wait for their answer (slice S1.76b, R-2319; FR-HRM-MSEC-08), on a host with one sign-in step that the test holds open.</summary>
public sealed class SignInThrottleTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private sealed class Recorded : ISignInLimitLog
    {
        public List<string?> Addresses { get; } = [];

        public Task RecordAsync(string signInStep, int limit, string? address, CancellationToken cancellationToken)
        {
            Addresses.Add(address);
            return Task.CompletedTask;
        }
    }

    private sealed class NoCustomer : ITenantContext
    {
        public bool IsResolved => false;

        public string TenantCode => throw new InvalidOperationException("no customer is bound");

        public TenantAccessMode AccessMode => throw new InvalidOperationException("no customer is bound");

        public IReadOnlySet<string> InstalledModules => new HashSet<string>();

        public string EnvironmentType => throw new InvalidOperationException("no customer is bound");
    }

    [Fact]
    [Trait("Requirement", "FR-HRM-MSEC-08")]
    public async Task FR_HRM_MSEC_08_S176b_M1_a_guess_whose_caller_hangs_up_before_the_answer_counts_like_a_failed_one()
    {
        using var entered = new SemaphoreSlim(0);
        using var ended = new SemaphoreSlim(0);
        var log = new Recorded();
        var builder = WebApplication.CreateBuilder();
        builder.WebHost.UseTestServer();
        builder.Logging.ClearProviders();
        builder.Services.AddSingleton<IStartupFilter, TestRemoteAddressFilter>();
        builder.Services.AddSingleton<IClock>(new TestClock());
        builder.Services.AddSingleton(new FailedSignInCounters(TimeProvider.System));
        builder.Services.AddSingleton(new SignInThrottleOptions { FailuresPerAddressPerMinute = 2 });
        builder.Services.AddSingleton<ISignInLimitLog>(log);
        builder.Services.AddSingleton<ITenantContext, NoCustomer>(); // as on the vendor console
        await using var app = builder.Build();
        app.Use(async (context, next) =>
        {
            try
            {
                await next(context);
            }
            finally
            {
                ended.Release();
            }
        });
        app.UseRouting();
        app.UseErpSignInThrottle();
        app.MapPost("/step", async (HttpContext http) =>
        {
            entered.Release();
            await Task.Delay(Timeout.InfiniteTimeSpan, http.RequestAborted);
        }).WithMetadata(new IdentityEndpointMetadata("anonymous", null, AllowedWhenReadOnly: true));
        app.MapPost("/other", () => Results.Ok()).WithMetadata(new IdentityEndpointMetadata("anonymous", null, AllowedWhenReadOnly: true));
        await app.StartAsync(Ct);
        using var client = app.GetTestClient();
        client.DefaultRequestHeaders.Add("X-Test-Remote-Address", "203.0.113.40");

        for (var i = 0; i < 2; i++)
        {
            using var hangUp = CancellationTokenSource.CreateLinkedTokenSource(Ct);
            var guess = client.PostAsync(new Uri("/step", UriKind.Relative), null, hangUp.Token);
            Assert.True(await entered.WaitAsync(TimeSpan.FromSeconds(60), Ct));
            await hangUp.CancelAsync();
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => guess);
            Assert.True(await ended.WaitAsync(TimeSpan.FromSeconds(60), Ct));
        }

        Assert.Equal(HttpStatusCode.TooManyRequests, (await client.PostAsync(new Uri("/step", UriKind.Relative), null, Ct)).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await client.PostAsync(new Uri("/other", UriKind.Relative), null, Ct)).StatusCode);
    }

    /// <summary>A body whose sender never finishes: every read says so and then waits for ever.</summary>
    private sealed class Trickle(SemaphoreSlim reading) : MemoryStream
    {
        public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            reading.Release();
            await Task.Delay(Timeout.InfiniteTimeSpan, cancellationToken);
            return 0;
        }
    }

    private sealed record Named(string? Login);

    [Fact]
    [Trait("Requirement", "FR-HRM-MSEC-08")]
    public async Task FR_HRM_MSEC_08_S176b_L7_requests_that_never_finish_sending_hold_no_place_and_stop_nobody()
    {
        using var reading = new SemaphoreSlim(0);
        var builder = WebApplication.CreateBuilder();
        builder.WebHost.UseTestServer();
        builder.Logging.ClearProviders();
        builder.Services.AddSingleton<IStartupFilter, TestRemoteAddressFilter>();
        builder.Services.AddSingleton<IClock>(new TestClock());
        builder.Services.AddSingleton(new FailedSignInCounters(TimeProvider.System));
        builder.Services.AddSingleton(new SignInThrottleOptions { FailuresPerAddressPerMinute = 2, Patience = TimeSpan.FromHours(1) });
        builder.Services.AddSingleton<ISignInLimitLog>(new Recorded());
        builder.Services.AddSingleton<ITenantContext, NoCustomer>();
        await using var app = builder.Build();
        app.Use((context, next) =>
        {
            if (context.Request.Headers.ContainsKey("X-Trickle"))
            {
                context.Request.Body = new Trickle(reading);
            }

            return next(context);
        });
        app.UseRouting();
        app.UseErpSignInThrottle();
        app.MapPost("/step", (Named body) => Results.Ok(body)).WithMetadata(new IdentityEndpointMetadata("anonymous", null, AllowedWhenReadOnly: true));
        await app.StartAsync(Ct);
        using var client = app.GetTestClient();
        client.DefaultRequestHeaders.Add("X-Test-Remote-Address", "203.0.113.43");
        using var hangUp = CancellationTokenSource.CreateLinkedTokenSource(Ct);
        var unfinished = Enumerable.Range(0, 5).Select(async _ =>
        {
            using var request = new HttpRequestMessage(HttpMethod.Post, "/step") { Content = JsonContent.Create(new Named("a")) };
            request.Headers.Add("X-Trickle", "1");
            using var answer = await client.SendAsync(request, hangUp.Token);
        }).ToArray();
        for (var i = 0; i < unfinished.Length; i++)
        {
            Assert.True(await reading.WaitAsync(TimeSpan.FromSeconds(60), Ct)); // each is being read now
        }

        // More of them than there are places, and still the next person is answered; so are more than there are places after the unfinished ones hung up: they are no failed sign-ins.
        async Task<HttpStatusCode> SignInAsync()
        {
            using var answer = await client.PostAsJsonAsync("/step", new Named("b"), Ct).WaitAsync(TimeSpan.FromSeconds(60), Ct);
            return answer.StatusCode;
        }

        Assert.Equal(HttpStatusCode.OK, await SignInAsync());
        await hangUp.CancelAsync();
        foreach (var request in unfinished)
        {
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => request);
        }

        for (var i = 0; i < 3; i++)
        {
            Assert.Equal(HttpStatusCode.OK, await SignInAsync());
        }
    }
}
