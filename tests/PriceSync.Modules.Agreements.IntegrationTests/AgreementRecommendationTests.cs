using System.Data.Common;
using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using FluentAssertions;
using Microsoft.AspNetCore.Hosting;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using PriceSync.Modules.Agreements.Persistence;
using PriceSync.Modules.OrganizationAccess.Contracts;
using PriceSync.Modules.OrganizationAccess.Domain;
using PriceSync.Modules.TradingRelationships.Persistence;

namespace PriceSync.Modules.Agreements.IntegrationTests;

public sealed partial class AgreementApiTests
{
    [Theory]
    [InlineData(false, false)]
    [InlineData(false, true)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public async Task Answered_cutoff_is_stable_when_later_write_uses_an_equal_or_earlier_timestamp(
        bool withdraw, bool clockMovesBackwards)
    {
        var scope = await PublicationScope();
        await using var app = scope.App;
        using var supplier = scope.Client;
        var first = await PublishSelectionTerms(supplier, scope.Agreement, scope.List);
        var cutoff = TimeProvider.System.GetUtcNow().AddMinutes(1);
        cutoff = cutoff.AddTicks(-(cutoff.UtcTicks % 10));
        var clock = new RecommendationTestClock(cutoff);
        await using var timed = app.WithWebHostBuilder(builder => builder.ConfigureServices(services =>
        {
            services.RemoveAll<TimeProvider>();
            services.AddSingleton<TimeProvider>(clock);
        }));
        using var client = timed.CreateClient();
        client.DefaultRequestHeaders.Add("organization_id", supplier.DefaultRequestHeaders.GetValues("organization_id"));
        (await At(cutoff.AddDays(1))).Should().Be(first.Id);
        (await At(cutoff)).Should().Be(first.Id);

        clock.Now = clockMovesBackwards ? cutoff.AddSeconds(-1) : cutoff.AddTicks(9);
        var request = Publication(scope.List);
        request["expectedLatestVersionId"] = first.Id;
        request["validFrom"] = "2026-10-28";
        using var written = withdraw
            ? await client.PostAsJsonAsync($"{first.Location}/withdraw", new { reason = "Superseded" })
            : await client.PostAsJsonAsync($"{scope.Agreement}/versions", request);
        written.StatusCode.Should().Be(withdraw ? HttpStatusCode.OK : HttpStatusCode.Created);
        var body = await written.Content.ReadFromJsonAsync<JsonElement>();
        var timestamp = body.GetProperty(withdraw ? "withdrawnAt" : "publishedAt").GetDateTimeOffset();
        timestamp.Should().Be(clockMovesBackwards ? cutoff.AddSeconds(-1) : cutoff);

        clock.Now = cutoff.AddSeconds(1);
        (await At(cutoff)).Should().Be(first.Id);
        (await At(clock.Now)).Should().Be(withdraw ? (Guid?)null : body.GetProperty("id").GetGuid());

        async Task<Guid?> At(DateTimeOffset time)
        {
            var encoded = Uri.EscapeDataString(time.ToString("O"));
            var result = await client.GetFromJsonAsync<JsonElement>(
                $"{scope.Agreement}/recommendation?evaluatedDate=2026-10-28&knowledgeCutoff={encoded}");
            var recommendation = result.GetProperty("recommendation");
            return recommendation.ValueKind == JsonValueKind.Null ? null : recommendation.GetProperty("id").GetGuid();
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Recommendation_at_the_same_cutoff_is_stable_across_an_in_flight_write(bool withdraw)
    {
        var scope = await PublicationScope();
        await using var app = scope.App;
        using var supplier = scope.Client;
        var first = await PublishSelectionTerms(supplier, scope.Agreement, scope.List);
        var writeTime = TimeProvider.System.GetUtcNow().AddMinutes(1);
        var clock = new RecommendationTestClock(writeTime);
        var gate = new CommitGate(failWinner: false);
        await using var writing = app.WithWebHostBuilder(builder => builder.ConfigureServices(services =>
        {
            services.RemoveAll<TimeProvider>();
            services.AddSingleton<TimeProvider>(clock);
            services.ConfigureDbContext<AgreementsDbContext>(options =>
                options.AddInterceptors(gate));
        }));
        using var writer = writing.CreateClient();
        var organization = supplier.DefaultRequestHeaders.GetValues("organization_id");
        writer.DefaultRequestHeaders.Add("organization_id", organization);
        var readGate = new RecommendationReadGate();
        await using var reading = app.WithWebHostBuilder(builder => builder.ConfigureServices(services =>
            services.ConfigureDbContext<AgreementsDbContext>(options => options.AddInterceptors(readGate))));
        using var reader = reading.CreateClient();
        reader.DefaultRequestHeaders.Add("organization_id", organization);
        var beforeWrite = writeTime.AddSeconds(-1);
        var cutoff = writeTime.AddSeconds(1);

        var request = Publication(scope.List);
        request["expectedLatestVersionId"] = first.Id;
        var pendingWrite = withdraw
            ? writer.PostAsJsonAsync($"{first.Location}/withdraw", new { reason = "Superseded" })
            : writer.PostAsJsonAsync($"{scope.Agreement}/versions", request);
        Task<Guid?> pendingRead;
        try
        {
            await gate.Entered.Task.WaitAsync(TimeSpan.FromSeconds(10));
            pendingRead = At(cutoff);
            await readGate.ReachedDatabase.Task.WaitAsync(TimeSpan.FromSeconds(10));
        }
        finally
        {
            gate.Release.TrySetResult();
        }

        using var written = await pendingWrite;
        written.StatusCode.Should().Be(withdraw ? HttpStatusCode.OK : HttpStatusCode.Created);
        Guid? expected = withdraw
            ? null
            : (await written.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("id").GetGuid();
        (await pendingRead).Should().Be(await At(cutoff));
        (await At(cutoff.AddSeconds(1))).Should().Be(expected);
        (await At(beforeWrite)).Should().Be(first.Id);

        async Task<Guid?> At(DateTimeOffset time)
        {
            var encoded = Uri.EscapeDataString(time.ToString("O"));
            var result = await reader.GetFromJsonAsync<JsonElement>(
                $"{scope.Agreement}/recommendation?evaluatedDate=2026-10-28&knowledgeCutoff={encoded}");
            var recommendation = result.GetProperty("recommendation");
            return recommendation.ValueKind == JsonValueKind.Null ? null : recommendation.GetProperty("id").GetGuid();
        }
    }

    private sealed class RecommendationReadGate : DbCommandInterceptor
    {
        internal TaskCompletionSource ReachedDatabase { get; } =
            new(TaskCreationOptions.RunContinuationsAsynchronously);

        public override ValueTask<InterceptionResult<int>> NonQueryExecutingAsync(DbCommand command,
            CommandEventData eventData, InterceptionResult<int> result, CancellationToken cancellationToken = default)
        {
            if (command.CommandText.Contains("FOR UPDATE", StringComparison.Ordinal))
                ReachedDatabase.TrySetResult();
            return ValueTask.FromResult(result);
        }

        public override ValueTask<DbDataReader> ReaderExecutedAsync(DbCommand command, CommandExecutedEventData eventData,
            DbDataReader result, CancellationToken cancellationToken = default)
        {
            // An unlocked implementation has already taken its snapshot once this SELECT has executed.
            if (command.CommandText.Contains("ORDER BY", StringComparison.Ordinal) &&
                command.CommandText.Contains("\"ValidFrom\"", StringComparison.Ordinal))
                ReachedDatabase.TrySetResult();
            return ValueTask.FromResult(result);
        }
    }

    [Fact]
    public async Task Recommendation_prefers_later_publication_time_over_ordinal_and_ignores_customer_choices()
    {
        var scope = await PublicationScope();
        await using var app = scope.App;
        using var supplier = scope.Client;
        var latestTime = new DateTimeOffset(2026, 11, 10, 12, 0, 0, TimeSpan.Zero);
        var clock = new RecommendationTestClock(latestTime);
        await using var timed = app.WithWebHostBuilder(builder => builder.ConfigureServices(services =>
        {
            services.RemoveAll<TimeProvider>();
            services.AddSingleton<TimeProvider>(clock);
        }));
        using var publisher = timed.CreateClient();
        publisher.DefaultRequestHeaders.Add("organization_id", supplier.DefaultRequestHeaders.GetValues("organization_id"));

        var recommended = await PublishSelectionTerms(publisher, scope.Agreement, scope.List);
        clock.Now = latestTime.AddDays(-1);
        var active = await PublishSelectionTerms(publisher, scope.Agreement, scope.List, recommended.Id);
        var accepted = await PublishSelectionTerms(publisher, scope.Agreement, scope.List, active.Id);
        var owner = await AddAcceptanceActor(scope.Customer, OrganizationRole.Owner);
        await using var customerApp = new ApiApplication(fixture.ConnectionString, owner);
        using var customer = AcceptanceClient(customerApp, scope.Customer);
        await ChangeSelection(customer, SelectionUrl(active.RelationshipId), null, active.Id);
        using var acceptance = await customer.PostAsync($"{accepted.Location}/acceptance", null);
        acceptance.StatusCode.Should().Be(HttpStatusCode.OK);

        var result = await customer.GetFromJsonAsync<JsonElement>(
            $"{scope.Agreement}/recommendation?evaluatedDate=2026-11-10&knowledgeCutoff=2026-11-10T12:00:00Z");
        result.GetProperty("recommendation").GetProperty("id").GetGuid().Should().Be(recommended.Id);
    }

    [Fact]
    public async Task Historical_recommendation_uses_only_facts_known_at_the_cutoff()
    {
        var scope = await PublicationScope();
        await using var app = scope.App;
        using var supplier = scope.Client;
        var firstTime = new DateTimeOffset(2026, 11, 1, 12, 0, 0, TimeSpan.Zero);
        var clock = new RecommendationTestClock(firstTime);
        await using var timed = app.WithWebHostBuilder(builder => builder.ConfigureServices(services =>
        {
            services.RemoveAll<TimeProvider>();
            services.AddSingleton<TimeProvider>(clock);
        }));
        using var client = timed.CreateClient();
        client.DefaultRequestHeaders.Add("organization_id", supplier.DefaultRequestHeaders.GetValues("organization_id"));
        var request = Publication(scope.List);
        using var first = await client.PostAsJsonAsync($"{scope.Agreement}/versions", request);
        first.StatusCode.Should().Be(HttpStatusCode.Created);
        var firstId = (await first.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("id").GetGuid();

        clock.Now = firstTime.AddDays(1);
        request["expectedLatestVersionId"] = firstId;
        request["validFrom"] = "2026-10-28";
        request["validTo"] = "2026-11-02";
        using var second = await client.PostAsJsonAsync($"{scope.Agreement}/versions", request);
        second.StatusCode.Should().Be(HttpStatusCode.Created);
        var secondId = (await second.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("id").GetGuid();
        request["expectedLatestVersionId"] = secondId;
        request["coverage"]![0]!["generalDiscount"] = 5m;
        using var third = await client.PostAsJsonAsync($"{scope.Agreement}/versions", request);
        third.StatusCode.Should().Be(HttpStatusCode.Created);
        var thirdId = (await third.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("id").GetGuid();

        clock.Now = firstTime.AddDays(2);
        request["expectedLatestVersionId"] = thirdId;
        request["validFrom"] = "2026-10-27";
        using var laterPublication = await client.PostAsJsonAsync($"{scope.Agreement}/versions", request);
        laterPublication.StatusCode.Should().Be(HttpStatusCode.Created);
        using var withdrawn = await client.PostAsJsonAsync($"{third.Headers.Location}/withdraw", new { reason = "Superseded" });
        withdrawn.StatusCode.Should().Be(HttpStatusCode.OK);
        await using (var db = new TradingRelationshipsDbContext(fixture.CreateRelationshipOptions()))
        {
            (await db.TradingRelationships.SingleAsync()).End(clock.Now);
            await db.SaveChangesAsync();
        }
        var route = $"{scope.Agreement}/recommendation";
        async Task<JsonElement> At(string date, string? cutoff = null)
        {
            var suffix = cutoff is null ? "" : $"&knowledgeCutoff={Uri.EscapeDataString(cutoff)}";
            return (await client.GetFromJsonAsync<JsonElement>($"{route}?evaluatedDate={date}{suffix}"))
                .GetProperty("recommendation");
        }

        (await At("2026-10-28", "2026-11-01T12:00:00Z")).GetProperty("id").GetGuid().Should().Be(firstId);
        var historical = await At("2026-11-02", "2026-11-02T13:00:00+01:00");
        historical.GetProperty("id").GetGuid().Should().Be(thirdId);
        historical.GetProperty("withdrawal").ValueKind.Should().Be(JsonValueKind.Null);
        (await At("2026-11-02")).GetProperty("id").GetGuid().Should().Be(secondId);
        (await At("2026-11-03")).GetProperty("id").GetGuid().Should().Be(firstId);
        (await At("2026-10-25")).ValueKind.Should().Be(JsonValueKind.Null);
        (await client.GetFromJsonAsync<JsonElement>(route)).GetProperty("recommendation")
            .GetProperty("id").GetGuid().Should().Be(firstId);
        using var invalid = await client.GetAsync($"{route}?evaluatedDate=2026-02-30&knowledgeCutoff=2026-11-02T12:00:00");
        invalid.StatusCode.Should().Be(HttpStatusCode.BadRequest);
        var errors = (await invalid.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("errors");
        errors.TryGetProperty("evaluatedDate", out _).Should().BeTrue();
        errors.TryGetProperty("knowledgeCutoff", out _).Should().BeTrue();
    }

    private sealed class RecommendationTestClock(DateTimeOffset now) : TimeProvider
    {
        internal DateTimeOffset Now { get; set; } = now;
        public override DateTimeOffset GetUtcNow() => Now;
    }

    [Fact]
    public async Task Recommendation_returns_the_published_version()
    {
        var scope = await PublicationScope();
        await using var app = scope.App;
        using var client = scope.Client;
        using var published = await client.PostAsJsonAsync($"{scope.Agreement}/versions", Publication(scope.List));
        published.StatusCode.Should().Be(HttpStatusCode.Created);
        var version = await published.Content.ReadFromJsonAsync<JsonElement>();
        var result = await client.GetFromJsonAsync<JsonElement>($"{scope.Agreement}/recommendation?evaluatedDate=2026-10-26");
        result.GetProperty("recommendation").GetProperty("id").GetGuid().Should().Be(version.GetProperty("id").GetGuid());

        using var sibling = await PostAgreement(client, version.GetProperty("tradingRelationshipId").GetGuid());
        sibling.StatusCode.Should().Be(HttpStatusCode.Created);
        var siblingResult = await client.GetFromJsonAsync<JsonElement>($"{sibling.Headers.Location}/recommendation?evaluatedDate=2026-10-26");
        siblingResult.GetProperty("recommendation").ValueKind.Should().Be(JsonValueKind.Null);

        var actor = new PersonId(Guid.CreateVersion7());
        var acting = await SeedOrganization(actor, "5560004615");
        await using var unrelatedApp = new ApiApplication(fixture.ConnectionString, actor);
        using var unrelated = unrelatedApp.CreateClient();
        unrelated.DefaultRequestHeaders.Add("organization_id", acting.ToString());
        using var denied = await unrelated.GetAsync($"{scope.Agreement}/recommendation");
        using var unknown = await unrelated.GetAsync($"/api/v1/agreements/{Guid.CreateVersion7()}/recommendation");
        denied.StatusCode.Should().Be(HttpStatusCode.NotFound);
        (await ProblemWithoutTrace(denied)).Should().Be(await ProblemWithoutTrace(unknown));
    }
}
