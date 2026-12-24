using System;
using System.Collections.Concurrent;
using System.IO;
using System.Diagnostics;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Net.Http.Json;
using System.Threading.Tasks;
using Coflnet.Sky.Core;
using Coflnet.Sky.McConnect.Controllers;
using Coflnet.Sky.McConnect.Models;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.TestHost;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using NUnit.Framework;

namespace Coflnet.Sky.McConnect;

public class AccountVerificationTests
{
    private const string McUuid = "d3bd71b83b194d36bb047d149b1cf476";
    private string database;
    private WebApplication server;
    private HttpClient client;
    private RecordingService service;
    private ConnectContext db;

    [SetUp]
    public async Task SetUp()
    {
        database = Path.Combine(Path.GetTempPath(), $"verify-{Guid.NewGuid():N}.db");
        var options = new DbContextOptionsBuilder<ConnectContext>().UseSqlite($"Data Source={database}").Options;
        db = new ConnectContext(options);
        await db.Database.EnsureCreatedAsync();
        var builder = WebApplication.CreateBuilder();
        builder.WebHost.UseTestServer();
        builder.Services.AddControllers().AddApplicationPart(typeof(ConnectController).Assembly).AddNewtonsoftJson();
        builder.Services.AddScoped(_ => new ConnectContext(options));
        builder.Services.AddSingleton<ConnectService>(sp => new RecordingService(sp));
        builder.Services.AddSingleton(new ActivitySource("verification-test"));
        server = builder.Build();
        server.MapControllers();
        await server.StartAsync();
        client = server.GetTestClient();
        service = (RecordingService)server.Services.GetRequiredService<ConnectService>();
    }

    [TearDown]
    public async Task TearDown()
    {
        client.Dispose();
        await server.DisposeAsync();
        db.Dispose();
        File.Delete(database);
    }

    [Test]
    public async Task DirectVerificationIsUnavailable()
    {
        using var response = await client.PostAsync("/Connect/user/42/verify", null);
        Assert.That(response.StatusCode, Is.AnyOf(HttpStatusCode.MethodNotAllowed, HttpStatusCode.NotFound));
        Assert.That(await db.Users.AnyAsync(), Is.False);
        Assert.That(service.Events, Is.Empty);
    }

    [Test]
    public async Task InternalChallengeRequiresANewPurchaseAndConsumesItOnce()
    {
        using var pending = await client.PostAsync($"/Connect/user/42?mcUuid={McUuid}", null);
        pending.EnsureSuccessStatusCode();
        var auctionId = Guid.NewGuid().ToString("N");
        using var reservation = await client.PostAsJsonAsync("/Connect/challenge", new { userId = "42", minecraftUuid = McUuid, auctionUuid = auctionId });
        Assert.That(reservation.StatusCode, Is.EqualTo(HttpStatusCode.NoContent));
        var challenge = await db.Challenges.AsNoTracking().SingleAsync();
        var sale = new SaveAuction { Uuid = auctionId, Bin = true, Bids = [new SaveBids { Bidder = McUuid, Timestamp = challenge.CreatedAt.AddSeconds(-1) }] };
        await service.Sold(sale);
        Assert.That(await db.McIds.AnyAsync(a => a.Verified), Is.False);
        sale.Bids[0].Timestamp = challenge.CreatedAt.AddSeconds(1);
        await service.Sold(sale);
        await service.Sold(sale);
        Assert.That(await db.McIds.AnyAsync(a => a.Verified), Is.True);
        Assert.That(service.Events, Has.Count.EqualTo(1));
    }

    [TestCase(true)]
    [TestCase(false)]
    public async Task InternalBidAndAuctionVerifyOnlyWithFreshMatchingEvidence(bool useBid)
    {
        using var pending = await client.PostAsync($"/Connect/user/42?mcUuid={McUuid}", null);
        pending.EnsureSuccessStatusCode();
        var account = await db.McIds.AsNoTracking().SingleAsync();
        var worker = new McConnectService(server.Configuration, server.Services.GetRequiredService<IServiceScopeFactory>(),
            service, NullLogger<McConnectService>.Instance);
        var code = service.GetAmount(McUuid, DateTime.UtcNow, account.Id);
        Task Observe(string player, long amount, DateTime when, bool bin = false)
        {
            var auction = new SaveAuction
            {
                Bin = bin,
                Uuid = Guid.NewGuid().ToString("N"), AuctioneerId = player, StartingBid = amount, Start = when,
                Bids = [new SaveBids { Bidder = player, Amount = amount, Timestamp = when }]
            };
            return useBid ? worker.NewBid(auction) : worker.NewAuction(auction);
        }

        await Observe(McUuid, code, account.CreatedAt.AddSeconds(-1));
        await Observe(McUuid, 1000, DateTime.UtcNow);
        await Observe("another-player", code, DateTime.UtcNow);
        if (useBid)
            await Observe(McUuid, code, DateTime.UtcNow, bin: true);
        Assert.That(await db.McIds.AnyAsync(a => a.Verified), Is.False);
        await Observe(McUuid, code, DateTime.UtcNow);
        Assert.That(await db.McIds.AnyAsync(a => a.Verified), Is.True);
        Assert.That(service.Events, Has.Count.EqualTo(1));
    }

    private sealed class RecordingService(IServiceProvider sp) : ConnectService(sp.GetRequiredService<IConfiguration>(),
        sp.GetRequiredService<IServiceScopeFactory>(), NullLogger<ConnectService>.Instance, null)
    {
        internal ConcurrentQueue<VerificationEvent> Events { get; } = new();
        internal override Task ProduceEvent(VerificationEvent verified)
        {
            Events.Enqueue(verified);
            return Task.CompletedTask;
        }
    }
}
