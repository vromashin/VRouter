using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using VR.RoutePlanner.Infrastructure;
using VR.RoutePlanner.Infrastructure.Legacy;
using Xunit;

namespace VR.RoutePlanner.Tests.Unit.Legacy;

/// <summary>
/// Регистрация чтения legacy-таблицы <c>Agvs</c>: <see cref="ILegacyAgvRepository"/> — синглтон,
/// его потребители (<c>SimpleTaskWorker</c>, <c>TaskCancellationWorker</c>) тоже синглтоны, поэтому
/// репозиторий обязан получать контекст из фабрики, а не держать scoped-контекст у себя.
/// Провайдер собирается с <c>ValidateScopes</c>, как в локальном запуске Api.
/// </summary>
public sealed class LegacyAgvRepositoryRegistrationTests
{
    [Fact]
    public void AddInfrastructure_ResolvesLegacyAgvRepositoryInScope()
    {
        using var provider = Build();

        using var scope = provider.CreateScope();
        var repository = scope.ServiceProvider.GetRequiredService<ILegacyAgvRepository>();

        Assert.NotNull(repository);
        Assert.IsType<LegacyAgvRepository>(repository);

        // Контекст по-прежнему доступен внутри области видимости: он нужен фабрике.
        Assert.NotNull(scope.ServiceProvider.GetRequiredService<LegacyReadDbContext>());
    }

    [Fact]
    public void AddInfrastructure_LegacyAgvRepositoryIsSingleton()
    {
        using var provider = Build();

        using var first = provider.CreateScope();
        using var second = provider.CreateScope();

        Assert.Same(
            first.ServiceProvider.GetRequiredService<ILegacyAgvRepository>(),
            second.ServiceProvider.GetRequiredService<ILegacyAgvRepository>());
    }

    private static ServiceProvider Build()
    {
        var configuration = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?>
            {
                [$"ConnectionStrings:{ServiceCollectionExtensions.ConnectionStringName}"] =
                    "Host=127.0.0.1;Port=1;Database=rms_none;Username=none;Password=none",
            })
            .Build();

        var services = new ServiceCollection();
        services.AddLogging();
        services.AddInfrastructure(configuration);

        return services.BuildServiceProvider(new ServiceProviderOptions { ValidateScopes = true });
    }
}
