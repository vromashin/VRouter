using VR.RoutePlanner.Application.Telemetry;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Options;
using VR.RoutePlanner.Application.Configuration;
using VR.RoutePlanner.Infrastructure.Persistence;
using VR.RoutePlanner.Infrastructure.Telemetry;
using Xunit;

namespace VR.RoutePlanner.Tests.Unit.Telemetry;

/// <summary>
/// Регистрация телеметрии: пустая строка подключения оставляет сервис без контекста
/// <c>vrp_telemetry</c>, заданная строка регистрирует фабрику контекста со своей историей
/// миграций. Проверка областей видимости включена, как в рабочем запуске.
/// </summary>
public sealed class TelemetryRegistrationTests
{
    private const string TelemetryConnectionString =
        "Host=192.168.89.131;Port=5432;Database=vrp_telemetry;Username=rms;Password=ntls";

    [Fact]
    public void EmptyConnectionString_DoesNotRegisterTelemetryContext()
    {
        using var provider = Build(new Dictionary<string, string?>
        {
            ["Telemetry:ConnectionString"] = string.Empty,
        });

        Assert.Null(provider.GetService<IDbContextFactory<TelemetryDbContext>>());
        Assert.False(provider.GetRequiredService<IOptions<TelemetryOptions>>().Value.Enabled);
    }

    [Fact]
    public void EmptyConnectionString_DoesNotRegisterWriterAndIgnoresRecords()
    {
        using var provider = Build(new Dictionary<string, string?>
        {
            ["Telemetry:ConnectionString"] = string.Empty,
        });

        var sink = provider.GetRequiredService<ITelemetrySink>();
        var counters = provider.GetRequiredService<TelemetryCounters>();

        // Заглушка вместо писателя: запись возвращает false, исключений и счетчиков нет.
        Assert.IsType<NullTelemetrySink>(sink);
        Assert.False(sink.EnqueueOrder(new TelemetryOrderRecord { Id = Guid.NewGuid(), OrderId = "ORD_1" }));
        Assert.Equal(new TelemetryMetrics(0, 0, 0, 0), counters.Snapshot());
    }

    [Fact]
    public void ConnectionString_RegistersStartupServiceAndWriter()
    {
        var services = BuildServices(new Dictionary<string, string?>
        {
            ["Telemetry:ConnectionString"] = TelemetryConnectionString,
        });

        Assert.Contains(services, descriptor => descriptor.ServiceType == typeof(TelemetryWriter));
        Assert.Contains(
            services,
            descriptor => descriptor.ServiceType == typeof(IHostedService)
                && descriptor.ImplementationType == typeof(TelemetryStartupService));
        Assert.DoesNotContain(
            services,
            descriptor => descriptor.ServiceType == typeof(ITelemetrySink)
                && descriptor.ImplementationType == typeof(NullTelemetrySink));
    }

    [Fact]
    public void ConnectionString_RegistersCleanupService()
    {
        using var provider = Build(new Dictionary<string, string?>
        {
            ["Telemetry:ConnectionString"] = TelemetryConnectionString,
        });

        // Чистка по сроку хранения поднимается вместе с писателем и агрегатами.
        Assert.Contains(provider.GetServices<IHostedService>(), service => service is TelemetryCleanupService);
    }

    [Fact]
    public void EmptyConnectionString_DoesNotRegisterCleanupService()
    {
        using var provider = Build(new Dictionary<string, string?>
        {
            ["Telemetry:ConnectionString"] = string.Empty,
        });

        Assert.DoesNotContain(provider.GetServices<IHostedService>(), service => service is TelemetryCleanupService);
    }

    [Fact]
    public void MissingSection_LeavesTelemetryDisabled()
    {
        using var provider = Build(new Dictionary<string, string?>());

        Assert.Null(provider.GetService<IDbContextFactory<TelemetryDbContext>>());

        var options = provider.GetRequiredService<IOptions<TelemetryOptions>>().Value;
        Assert.False(options.Enabled);
        Assert.Equal(200, options.BatchSize);
        Assert.Equal(3, options.AlternativesLimit);
    }

    [Fact]
    public void ConnectionString_RegistersContextWithOwnHistoryTable()
    {
        using var provider = Build(new Dictionary<string, string?>
        {
            ["Telemetry:ConnectionString"] = TelemetryConnectionString,
        });

        var factory = provider.GetRequiredService<IDbContextFactory<TelemetryDbContext>>();
        using var context = factory.CreateDbContext();

        Assert.True(provider.GetRequiredService<IOptions<TelemetryOptions>>().Value.Enabled);
        Assert.Equal(TelemetryConnectionString, context.Database.GetConnectionString());

        // История миграций своя: таблица телеметрии не совпадает с историей базы rms.
        Assert.NotEqual(MigrationRunner.HistoryTable, TelemetryMigrationRunner.HistoryTable);
    }

    [Fact]
    public void MetricWeights_GivenAsSingleString_AreParsed()
    {
        using var provider = Build(new Dictionary<string, string?>
        {
            ["Telemetry:ConnectionString"] = string.Empty,
            ["Telemetry:MetricWeights"] = "2,1,0.5,3,1",
        });

        var options = provider.GetRequiredService<IOptions<TelemetryOptions>>().Value;

        Assert.Equal(new double[] { 2, 1, 0.5, 3, 1 }, options.MetricWeights);
        Assert.Null(options.Validate());
    }

    [Fact]
    public void MetricWeights_GivenAsIndexedKeys_AreBound()
    {
        using var provider = Build(new Dictionary<string, string?>
        {
            ["Telemetry:MetricWeights:0"] = "4",
            ["Telemetry:MetricWeights:1"] = "1",
            ["Telemetry:MetricWeights:2"] = "1",
            ["Telemetry:MetricWeights:3"] = "1",
            ["Telemetry:MetricWeights:4"] = "1",
        });

        Assert.Equal(new double[] { 4, 1, 1, 1, 1 }, provider.GetRequiredService<IOptions<TelemetryOptions>>().Value.MetricWeights);
    }

    [Fact]
    public void UnparsableMetricWeights_FailValidation()
    {
        using var provider = Build(new Dictionary<string, string?>
        {
            ["Telemetry:MetricWeights"] = "1,1,1",
        });

        var error = Assert.Throws<OptionsValidationException>(
            () => provider.GetRequiredService<IOptions<TelemetryOptions>>().Value);

        Assert.Contains("MetricWeights", error.Message, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("BatchSize", "0")]
    [InlineData("FlushSeconds", "0")]
    [InlineData("ChannelCapacity", "-1")]
    [InlineData("RawRetentionDays", "0")]
    [InlineData("AlternativesLimit", "0")]
    public void NonPositiveValues_FailValidationOnStart(string key, string value)
    {
        using var provider = Build(new Dictionary<string, string?>
        {
            [$"Telemetry:{key}"] = value,
        });

        var error = Assert.Throws<OptionsValidationException>(
            () => provider.GetRequiredService<IOptions<TelemetryOptions>>().Value);

        Assert.Contains(key, error.Message, StringComparison.Ordinal);
    }

    private static ServiceProvider Build(Dictionary<string, string?> settings) =>
        BuildServices(settings).BuildServiceProvider(new ServiceProviderOptions { ValidateScopes = true });

    private static ServiceCollection BuildServices(Dictionary<string, string?> settings)
    {
        var configuration = new ConfigurationBuilder()
            .AddInMemoryCollection(settings)
            .Build();

        var services = new ServiceCollection();
        services.AddLogging();
        services.AddTelemetry(configuration);

        return services;
    }
}
