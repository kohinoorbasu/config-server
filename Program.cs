using Steeltoe.Configuration.Placeholder;
using Scalar.AspNetCore;
using Azure.Extensions.AspNetCore.Configuration.Secrets;

var builder = WebApplication.CreateBuilder(args);

builder.Configuration.AddPlaceholderResolver();
builder.Services.AddOpenApi();

var keyVaultUri = builder.Configuration["ConfigServer:KeyVault"];
builder.Configuration.AddAzureKeyVault(
    new Uri(keyVaultUri ?? throw new ArgumentNullException(nameof(keyVaultUri))), 
    new Azure.Identity.DefaultAzureCredential());

builder.Services.AddSingleton<JsonConfigRepository>();
var app = builder.Build();

app.MapOpenApi();
app.MapScalarApiReference();

app.MapGet("/", () => Results.Ok(new
{
    service = "json-config-server",
    endpoints = new[]
    {
        "/{application}/{profile}",
        "/{application}/{profile}/{label}"
    }
}));

app.MapGet("/actuator/health", () => Results.Ok(new { status = "UP" }));

app.MapGet("/{application}/{profile}", (
    string application,
    string profile,
    JsonConfigRepository repository) =>
{
    var environment = repository.GetEnvironment(application, profile);
    return Results.Ok(environment);
});

app.MapGet("/{application}/{profile}/{label}", (
    string application,
    string profile,
    string label,
    JsonConfigRepository repository) =>
{
    var environment = repository.GetEnvironment(application, profile, label);
    return Results.Ok(environment);
});

app.Run();

sealed class JsonConfigRepository
{
    private readonly ILogger<JsonConfigRepository> _logger;
    private readonly string _configRoot;
    private readonly IConfiguration _configuration;

    public JsonConfigRepository(IConfiguration configuration, 
        IWebHostEnvironment environment, 
        ILogger<JsonConfigRepository> logger)
    {
        var configuredRoot = configuration["ConfigServer:RepositoryPath"];
        
        _logger = logger;
        _configuration = configuration;    
        _configRoot = Path.GetFullPath(
            Path.Combine(environment.ContentRootPath, configuredRoot ?? "config-repo"));

    }

    public EnvironmentResponse GetEnvironment(string application, string profile, string? label = null)
    {
        var profiles = profile
            .Split(',', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries);

        var orderedSources = new List<(string Name, IDictionary<string, string> Values)>();

        foreach (var profileName in profiles.DefaultIfEmpty("default"))
        {
            orderedSources.AddRange(LoadSources("application", profileName));
            orderedSources.AddRange(LoadSources(application, profileName));
            orderedSources.AddRange(LoadFromAKV(label!));
        }

        if (label == null)
        {
            var configs = orderedSources                
                .Select(source => new PropertySourceResponse(source.Name, source.Values))
                .ToArray();

            return new EnvironmentResponse(
            Name: application,
            Profiles: profiles,
            Label: label ?? "main",
            Version: null,
            State: null,
            PropertySources: configs);    
        }
        else
        {
            var configs = orderedSources
            .Where(source => source.Name?.EndsWith($"{application.ToLower()}-{profile.ToLower()}.json", StringComparison.OrdinalIgnoreCase) == true)
            .ToDictionary(
                source => source.Name!,
                source => source.Values,
                StringComparer.OrdinalIgnoreCase)
            .Values
            .SelectMany(dict => dict)
            .ToDictionary(pair => pair.Key, pair => pair.Value, StringComparer.OrdinalIgnoreCase)
            .Where(x => x.Key.Equals(label, StringComparison.OrdinalIgnoreCase))
            .Select(pair => new PropertySourceResponse(pair.Key, new Dictionary<string, string> { { pair.Key, pair.Value } }))
            .ToArray();

            return new EnvironmentResponse(
            Name: application,
            Profiles: profiles,
            Label: label ?? "main",
            Version: null,
            State: null,
            PropertySources: configs);  
        }
    }

    private IEnumerable<(string Name, IDictionary<string, string> Values)> LoadSources(string application, string profile)
    {
        var basePath = (!string.IsNullOrWhiteSpace(application) &&
                        application.Equals("application", StringComparison.OrdinalIgnoreCase))
            ? _configRoot
            : Path.Combine(_configRoot, application);

        var baseFile = Path.Combine(basePath, $"{application}.json");
        var profileFile = Path.Combine(basePath, $"{application}-{profile}.json");

        foreach (var file in new[] { baseFile, profileFile })
        {
            if (!File.Exists(file))
            {
                continue;
            }

            _logger.LogInformation("Loading config source: {Path}", file);

            var values = new ConfigurationBuilder()
                .AddJsonFile(file, optional: false, reloadOnChange: false)
                .Build()
                .AsEnumerable()
                .Where(pair => pair.Value is not null)
                .ToDictionary(
                    pair => pair.Key.Replace(':', '.'),
                    pair => pair.Value!,
                    StringComparer.OrdinalIgnoreCase);

            yield return (Path.GetFileName(file), values);
        }
    }

    private IEnumerable<(string Name, IDictionary<string, string> Values)> LoadFromAKV(string label)
    {
        var root = (IConfigurationRoot)_configuration;
        var provider = root
            .Providers
            .FirstOrDefault(p => p is AzureKeyVaultConfigurationProvider);
        
        var values = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);

        if (provider != null)
        {
            foreach (var kv in _configuration.AsEnumerable())
            {
                if (provider.TryGet(kv.Key, out var value))
                    values.Add(kv.Key, value!);
            }                      

            return
            [
                ("AzureKeyVaultConfigurationProvider", values)
            ];
        }
        return Enumerable.Empty<(string Name, IDictionary<string, string> Values)>();
    }
}

record EnvironmentResponse(
    string Name,
    string[] Profiles,
    string Label,
    string? Version,
    string? State,
    PropertySourceResponse[] PropertySources);

record PropertySourceResponse(string Name, IDictionary<string, string> Source);
