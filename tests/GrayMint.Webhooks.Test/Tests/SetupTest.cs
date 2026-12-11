using GrayMint.Webhooks.Persistence;
using GrayMint.Webhooks.Test.Helper;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Storage;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;

namespace GrayMint.Webhooks.Test.Tests;

[TestClass]
public class SetupTest : TestBase
{
    // a host's start, which checks the tables
    private async Task Start(TestWebhookHost host)
    {
        foreach (var hostedService in host.Services.GetServices<IHostedService>().OfType<WebhooksStartup>())
            await hostedService.StartAsync(TestCt);
    }

    [TestMethod]
    [EveryDatabase]
    public async Task Setup_makes_the_database_its_tables_and_their_version_any_number_of_times(
        TestDatabaseProvider provider)
    {
        await using var host = CreateEmptyTestWebhookHost(provider);

        await host.Services.UseGrayMintWebhooks(TestCt);
        await host.Services.UseGrayMintWebhooks(TestCt);
        await Start(host);

        await using var dbContext = host.CreateDbContext();
        var metadata = await dbContext.Metadata.AsNoTracking().SingleAsync();
        Assert.AreEqual(WebhooksSchema.Version, metadata.SchemaVersion);
    }

    [TestMethod]
    [EveryDatabase]
    public async Task Setup_puts_the_tables_beside_the_hosts_own_on_its_connection(TestDatabaseProvider provider)
    {
        await using var host = CreateEmptyTestWebhookHost(provider, onHostConnection: true);
        await host.CreateHostDatabase();
        await using var scope = host.Services.CreateAsyncScope();
        var shopDbContext = scope.ServiceProvider.GetRequiredService<TestShopDbContext>();
        shopDbContext.Orders.Add(new TestOrder { State = "new" });
        await shopDbContext.SaveChangesAsync();

        await host.Services.UseGrayMintWebhooks(TestCt);
        await host.Services.UseGrayMintWebhooks(TestCt);
        await Start(host);

        Assert.AreEqual(1, await shopDbContext.Orders.CountAsync(), "the host's table is left as it was");
    }

    [TestMethod]
    [EveryDatabase]
    public async Task Start_refuses_a_database_without_the_tables(TestDatabaseProvider provider)
    {
        await using var host = CreateEmptyTestWebhookHost(provider);
        await using var dbContext = host.CreateDbContext();
        await dbContext.GetService<IRelationalDatabaseCreator>().CreateAsync();

        var exception = await Assert.ThrowsExactlyAsync<InvalidOperationException>(() => Start(host));

        Assert.Contains("UseGrayMintWebhooks", exception.Message);
    }

    [TestMethod]
    [EveryDatabase]
    public async Task Setup_refuses_a_database_with_only_some_of_the_tables_and_changes_nothing(
        TestDatabaseProvider provider)
    {
        await using var host = await CreateTestWebhookHost(provider);
        await using var dbContext = host.CreateDbContext();
        await dbContext.Database.ExecuteSqlRawAsync($"DROP TABLE {WebhooksSchema.Name}.\"{WebhooksSchema.AttemptsTable}\"");

        var exception = await Assert.ThrowsExactlyAsync<InvalidOperationException>(
            () => host.Services.UseGrayMintWebhooks(TestCt));

        Assert.Contains("Only some of the webhooks' tables", exception.Message);
        await using var check = host.CreateDbContext();
        Assert.AreEqual(0, await check.Messages.CountAsync(), "the messages' table is still there");
        var tableCount = await check.Database
            .SqlQueryRaw<int>("SELECT CAST(COUNT(*) AS int) AS \"Value\" FROM INFORMATION_SCHEMA.TABLES WHERE TABLE_SCHEMA = '" +
                              WebhooksSchema.Name + "'")
            .SingleAsync();

        Assert.AreEqual(2, tableCount, "the dropped table was not made again");
    }

    [TestMethod]
    public void Context_refuses_a_database_that_is_neither_of_the_two()
    {
        var options = new DbContextOptionsBuilder<WebhooksDbContext>().UseInMemoryDatabase("webhooks").Options;
        using var dbContext = new WebhooksDbContext(options);

        // Assert.ThrowsExactly calls it at once
        // ReSharper disable once AccessToDisposedClosure
        var exception = Assert.ThrowsExactly<NotSupportedException>(() => dbContext.Model);

        Assert.AreEqual(
            "The webhooks run on PostgreSQL and SQL Server, and their context was given Microsoft.EntityFrameworkCore.InMemory.",
            exception.Message);
    }

    // Tables of version 1, where a message's address was required, are taken to this version in place, by any number of
    // setups: a message queued before keeps its address, and one with none can be queued after.
    [TestMethod]
    [EveryDatabase]
    public async Task Setup_takes_tables_of_version_1_to_this_one_and_keeps_their_messages(TestDatabaseProvider provider)
    {
        await using var host = await CreateTestWebhookHost(provider);
        var before = await host.Queue(new Uri("https://example.com/webhooks"));
        await using (var dbContext = host.CreateDbContext()) {
            await dbContext.Database.ExecuteSqlRawAsync(provider == TestDatabaseProvider.PostgreSql
                ? $"ALTER TABLE \"{WebhooksSchema.Name}\".\"{WebhooksSchema.MessagesTable}\" ALTER COLUMN \"Url\" SET NOT NULL"
                : $"ALTER TABLE [{WebhooksSchema.Name}].[{WebhooksSchema.MessagesTable}] ALTER COLUMN [Url] " +
                  $"nvarchar({WebhookLimits.MaxUrlLength}) NOT NULL");

            await dbContext.Metadata.ExecuteUpdateAsync(setters => setters.SetProperty(x => x.SchemaVersion, 1));
        }

        await Assert.ThrowsExactlyAsync<InvalidOperationException>(() => Start(host), "version 1 is not this build's");
        await host.Services.UseGrayMintWebhooks(TestCt);
        await host.Services.UseGrayMintWebhooks(TestCt);
        await Start(host);

        await using var check = host.CreateDbContext();
        Assert.AreEqual(WebhooksSchema.Version, (await check.Metadata.AsNoTracking().SingleAsync()).SchemaVersion);
        Assert.AreEqual(new Uri("https://example.com/webhooks"), (await host.Get(before.MessageId)).Url);
        Assert.IsNull((await host.Queue(url: null, subject: "after")).Url);
    }

    [TestMethod]
    [EveryDatabase]
    public async Task Start_refuses_tables_of_another_version(TestDatabaseProvider provider)
    {
        await using var host = await CreateTestWebhookHost(provider);
        await using var dbContext = host.CreateDbContext();
        await dbContext.Metadata.ExecuteUpdateAsync(
            setters => setters.SetProperty(x => x.SchemaVersion, WebhooksSchema.Version + 1));

        var exception = await Assert.ThrowsExactlyAsync<InvalidOperationException>(() => Start(host));

        Assert.Contains($"are of version {WebhooksSchema.Version + 1}", exception.Message);
    }

    [TestMethod]
    [EveryDatabase]
    public async Task Setup_refuses_a_context_that_retries_on_failure(TestDatabaseProvider provider)
    {
        await using var host = CreateEmptyTestWebhookHost(provider);
        var services = new ServiceCollection();
        services.AddGrayMintWebhooks();
        var connectionString = host.ConnectionString;
        services.AddGrayMintWebhooksDb(options => {
            if (provider == TestDatabaseProvider.PostgreSql)
                options.UseNpgsql(connectionString, x => x.EnableRetryOnFailure());
            else
                options.UseSqlServer(connectionString, x => x.EnableRetryOnFailure());
        });

        await using var serviceProvider = services.BuildServiceProvider();

        var exception = await Assert.ThrowsExactlyAsync<InvalidOperationException>(
            () => serviceProvider.UseGrayMintWebhooks(TestCt));

        Assert.Contains("EnableRetryOnFailure", exception.Message);
    }
}
