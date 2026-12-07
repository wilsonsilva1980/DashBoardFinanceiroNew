using System.Globalization;
using System.Text.RegularExpressions;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using MongoDB.Driver;

namespace Financeiro.Infrastructure.Logging;

public static partial class MongoLoggingConfiguration
{
    public const string SectionName = "MongoLogging";
    public const string ConnectionStringName = "MongoLogging";

    /// <summary>
    /// Registers the optional MongoDB log destination. When <c>MongoLogging:Enabled</c> is not true nothing is
    /// registered and no connection is attempted. Invalid settings fail at startup without echoing secrets.
    /// </summary>
    public static IServiceCollection AddMongoApplicationLogging(this IServiceCollection services, IConfiguration configuration,
        string environmentName, string serviceName, string? serviceVersion)
    {
        var options = Read(configuration, environmentName);
        if (options is null) return services;

        var provider = configuration["Database:Provider"];
        services.AddSingleton(options);
        services.AddSingleton(new LogServiceInfo(serviceName, string.IsNullOrWhiteSpace(serviceVersion) ? "unknown" : serviceVersion,
            environmentName, string.IsNullOrWhiteSpace(provider) ? "unknown" : provider, Environment.MachineName));
        services.AddSingleton<IMongoClient>(_ => new MongoClient(CreateClientSettings(options)));
        services.AddSingleton(_ => new LogDiagnostics(interval: options.DroppedReportInterval));
        services.AddSingleton<LogQueue>();
        services.AddSingleton<LogEntryFactory>(provider => new LogEntryFactory(options, provider.GetRequiredService<LogServiceInfo>()));
        services.AddSingleton<ILogDocumentSink, MongoLogDocumentSink>();
        services.AddSingleton<ILoggerProvider, MongoLoggerProvider>();
        services.AddSingleton<MongoLogWriter>(provider => new MongoLogWriter(provider.GetRequiredService<LogQueue>(),
            provider.GetRequiredService<ILogDocumentSink>(), options, provider.GetRequiredService<LogDiagnostics>()));
        services.AddSingleton<MongoLogIndexInitializer>();
        // The index initializer starts first and runs in the background; the writer starts right after it.
        services.AddHostedService(provider => provider.GetRequiredService<MongoLogIndexInitializer>());
        services.AddHostedService(provider => provider.GetRequiredService<MongoLogWriter>());
        return services;
    }

    /// <summary>Reads and validates the section; returns <c>null</c> when the destination is disabled.</summary>
    public static MongoLoggingOptions? Read(IConfiguration configuration, string environmentName)
    {
        var section = configuration.GetSection(SectionName);
        if (!ReadBool(section, "Enabled", false)) return null;

        var connection = configuration.GetConnectionString(ConnectionStringName);
        if (string.IsNullOrWhiteSpace(connection))
            throw new InvalidOperationException(
                $"MongoLogging:Enabled is true but ConnectionStrings:{ConnectionStringName} is missing. Configure it with User Secrets in Development or the ConnectionStrings__{ConnectionStringName} environment variable. See Projetos/README.md.");
        try
        {
            _ = MongoUrl.Create(connection);
        }
        catch (Exception exception) when (exception is MongoConfigurationException or ArgumentException or FormatException)
        {
            // The parser message may contain the connection string; never surface it.
            throw new InvalidOperationException($"ConnectionStrings:{ConnectionStringName} is not a valid MongoDB connection string.");
        }

        var queueCapacity = ReadInt(section, "QueueCapacity", 10_000, 100, 1_000_000);
        var batchSize = ReadInt(section, "BatchSize", 100, 1, 10_000);
        if (batchSize > queueCapacity)
            throw new InvalidOperationException("MongoLogging:BatchSize must not exceed MongoLogging:QueueCapacity.");

        return new MongoLoggingOptions
        {
            ConnectionString = connection,
            DatabaseName = ReadName(section, "DatabaseName", "financeiro_logs"),
            CollectionName = ReadName(section, "CollectionName", "application_logs"),
            MinimumLevel = ReadLevel(section, "MinimumLevel", LogLevel.Information),
            QueueCapacity = queueCapacity,
            BatchSize = batchSize,
            FlushInterval = TimeSpan.FromSeconds(ReadInt(section, "FlushIntervalSeconds", 2, 1, 300)),
            ServerSelectionTimeout = TimeSpan.FromMilliseconds(ReadInt(section, "ServerSelectionTimeoutMs", 2000, 100, 60_000)),
            ConnectTimeout = TimeSpan.FromMilliseconds(ReadInt(section, "ConnectTimeoutMs", 2000, 100, 60_000)),
            SocketTimeout = TimeSpan.FromMilliseconds(ReadInt(section, "SocketTimeoutMs", 3000, 100, 60_000)),
            WaitQueueTimeout = TimeSpan.FromMilliseconds(ReadInt(section, "WaitQueueTimeoutMs", 2000, 100, 60_000)),
            MaxPoolSize = ReadInt(section, "MaxPoolSize", 5, 1, 100),
            RetentionDays = ReadInt(section, "RetentionDays", 30, 1, 3650),
            IncludeStackTrace = ReadBool(section, "IncludeStackTrace", DefaultIncludeStackTrace(environmentName))
        };
    }

    public static bool DefaultIncludeStackTrace(string environmentName) =>
        string.Equals(environmentName, "Development", StringComparison.OrdinalIgnoreCase) ||
        string.Equals(environmentName, "Staging", StringComparison.OrdinalIgnoreCase);

    public static MongoClientSettings CreateClientSettings(MongoLoggingOptions options)
    {
        var settings = MongoClientSettings.FromConnectionString(options.ConnectionString);
        settings.ServerSelectionTimeout = options.ServerSelectionTimeout;
        settings.ConnectTimeout = options.ConnectTimeout;
        settings.SocketTimeout = options.SocketTimeout;
        settings.WaitQueueTimeout = options.WaitQueueTimeout;
        settings.MaxConnectionPoolSize = options.MaxPoolSize;
        settings.MinConnectionPoolSize = 0;
        settings.RetryWrites = false;
        settings.ApplicationName = "financeiro-logging";
        return settings;
    }

    private static bool ReadBool(IConfigurationSection section, string key, bool fallback)
    {
        var raw = section[key];
        if (string.IsNullOrWhiteSpace(raw)) return fallback;
        return bool.TryParse(raw, out var value)
            ? value
            : throw new InvalidOperationException($"MongoLogging:{key} must be true or false.");
    }

    private static int ReadInt(IConfigurationSection section, string key, int fallback, int min, int max)
    {
        var raw = section[key];
        if (string.IsNullOrWhiteSpace(raw)) return fallback;
        return int.TryParse(raw, NumberStyles.Integer, CultureInfo.InvariantCulture, out var value) && value >= min && value <= max
            ? value
            : throw new InvalidOperationException($"MongoLogging:{key} must be an integer between {min} and {max}.");
    }

    private static string ReadName(IConfigurationSection section, string key, string fallback)
    {
        var raw = section[key];
        if (string.IsNullOrWhiteSpace(raw)) return fallback;
        return NamePattern().IsMatch(raw)
            ? raw
            : throw new InvalidOperationException($"MongoLogging:{key} must have 1 to 64 letters, digits, '_' or '-'.");
    }

    private static LogLevel ReadLevel(IConfigurationSection section, string key, LogLevel fallback)
    {
        var raw = section[key];
        if (string.IsNullOrWhiteSpace(raw)) return fallback;
        return Enum.TryParse<LogLevel>(raw, ignoreCase: true, out var level) && Enum.IsDefined(level) && level != LogLevel.None
            ? level
            : throw new InvalidOperationException($"MongoLogging:{key} must be Trace, Debug, Information, Warning, Error or Critical.");
    }

    [GeneratedRegex("^[A-Za-z0-9_-]{1,64}$")]
    private static partial Regex NamePattern();
}
