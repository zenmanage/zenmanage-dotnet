using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Caching.Distributed;
using Microsoft.Extensions.DependencyInjection;
using Zenmanage.AspNetCore;
using Zenmanage.Flagging;

namespace Zenmanage.Tests.AspNetCore;

public class ServiceCollectionExtensionsTests
{
    [Fact]
    public void AddZenmanage_WithConfig_RegistersIZenmanageClientAsSingleton()
    {
        var services = new ServiceCollection();
        var config = new Config("srv_test_token");

        services.AddZenmanage(config);
        var provider = services.BuildServiceProvider();

        var client1 = provider.GetRequiredService<IZenmanageClient>();
        var client2 = provider.GetRequiredService<IZenmanageClient>();

        Assert.NotNull(client1);
        Assert.Same(client1, client2);
    }

    [Fact]
    public void AddZenmanage_WithConfig_RegistersIFlagManagerAsScoped()
    {
        var services = new ServiceCollection();
        var config = new Config("srv_test_token");

        services.AddZenmanage(config);

        var descriptor = services.FirstOrDefault(d => d.ServiceType == typeof(IFlagManager));
        Assert.NotNull(descriptor);
        Assert.Equal(ServiceLifetime.Scoped, descriptor!.Lifetime);
    }

    [Fact]
    public void AddZenmanage_WithBuilder_RegistersIZenmanageClientAsSingleton()
    {
        var services = new ServiceCollection();

        services.AddZenmanage(b => b.WithEnvironmentToken("srv_test_token"));
        var provider = services.BuildServiceProvider();

        var client = provider.GetRequiredService<IZenmanageClient>();
        Assert.NotNull(client);
    }

    [Fact]
    public void AddZenmanage_WithBuilder_IFlagManagerResolvesFromScope()
    {
        var services = new ServiceCollection();
        services.AddZenmanage(b => b.WithEnvironmentToken("srv_test_token"));
        var provider = services.BuildServiceProvider();

        using var scope = provider.CreateScope();
        var flags = scope.ServiceProvider.GetRequiredService<IFlagManager>();
        Assert.NotNull(flags);
    }

    [Fact]
    public void AddZenmanage_CalledTwice_DoesNotRegisterDuplicates()
    {
        var services = new ServiceCollection();
        var config = new Config("srv_test_token");

        services.AddZenmanage(config);
        services.AddZenmanage(config);

        var clientRegistrations = services.Where(d => d.ServiceType == typeof(IZenmanageClient)).ToList();
        Assert.Single(clientRegistrations);
    }

    [Fact]
    public void AddZenmanage_IFlagManagerWithinSameScope_ReturnsSameInstance()
    {
        var services = new ServiceCollection();
        services.AddZenmanage(new Config("srv_test_token"));
        var provider = services.BuildServiceProvider();

        using var scope = provider.CreateScope();
        var flags1 = scope.ServiceProvider.GetRequiredService<IFlagManager>();
        var flags2 = scope.ServiceProvider.GetRequiredService<IFlagManager>();

        // Within the same scope the same instance should be returned
        Assert.Same(flags1, flags2);
    }

    [Fact]
    public async Task AddZenmanage_WithTheServiceProvider_CanUseTheDistributedCacheOfTheApplication()
    {
        var services = new ServiceCollection();
        services.AddDistributedMemoryCache();
        services.AddZenmanage((provider, builder) => builder
            .WithEnvironmentToken("srv_test_token")
            .WithUsageReporting(false)
            .WithDistributedCache(provider.GetRequiredService<IDistributedCache>(), "my-app:"));
        await using var provider = services.BuildServiceProvider();
        await provider.GetRequiredService<IDistributedCache>()
            .SetStringAsync("my-app:zenmanage_dotnet_rules_v1_941a0698b77d0343", Helpers.RulesFixtures.Entry("saved"));

        using var scope = provider.CreateScope();

        Assert.Equal("saved", await Helpers.RulesFixtures.Serve(scope.ServiceProvider.GetRequiredService<IFlagManager>()));
    }

    [Fact]
    public async Task AddZenmanage_RequestsShareOneLoad_AlsoWhenTheirFlagManagersAreMadeBeforeIt()
    {
        var gate = new Helpers.Gate();
        var requests = 0;
        var handler = new Helpers.TestHttpMessageHandler(async (request, cancellationToken) =>
        {
            Interlocked.Increment(ref requests);
            await gate.PassAsync(cancellationToken);
            return Helpers.TestHttpMessageHandler.Json(request.RequestUri!.Host == "cdn.example.test"
                ? Helpers.RulesFixtures.Entry("live")
                : """{"data":{"cdn":"https://cdn.example.test","path":"/flags.json"}}""");
        });
        var services = new ServiceCollection();
        services.AddZenmanage(builder => builder
            .WithEnvironmentToken("srv_test_token")
            .WithUsageReporting(false)
            .WithHttpClientFactory(() => new HttpClient(handler)));
        await using var provider = services.BuildServiceProvider();
        var accessor = provider.GetRequiredService<IHttpContextAccessor>();

        // Two requests, each with a context of its own, so each has a copy of the manager.
        var scopes = new List<IServiceScope>();
        var managers = new List<IFlagManager>();
        foreach (var user in new[] { "alice", "bob" })
        {
            var scope = provider.CreateScope();
            scopes.Add(scope);
            accessor.HttpContext = new DefaultHttpContext
            {
                RequestServices = scope.ServiceProvider,
                Items = { [ZenmanageMiddleware.ContextItemKey] = Contexting.Context.Single("user", user) },
            };
            managers.Add(scope.ServiceProvider.GetRequiredService<IFlagManager>());
        }

        Assert.NotSame(managers[0], managers[1]);
        var calls = managers.Select(flags => Helpers.RulesFixtures.Serve(flags)).ToArray();
        await gate.Reached;
        gate.Open();

        Assert.Equal(["live", "live"], await Task.WhenAll(calls));
        // One for the metadata and one for the file.
        Assert.Equal(2, requests);
        scopes.ForEach(scope => scope.Dispose());
    }
}
