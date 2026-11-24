using System.Text.Json;
using System.Text.Json.Serialization;
using System.Threading.RateLimiting;
using Microsoft.Extensions.Options;
using TsiaCoach.WebApi;
using TsiaCoach.WebApi.Agents;
using TsiaCoach.WebApi.EndPoints;
using TsiaCoach.WebApi.Attempts;
using TsiaCoach.WebApi.CoachingAgents;
using TsiaCoach.WebApi.PlaygroundEvents;
using TsiaCoach.WebApi.ScaffoldSessions;

var builder = WebApplication.CreateBuilder(args);

bool aiEnabled = builder.Configuration.GetValue("AI:Enabled", true);
if (aiEnabled)
{
    builder.Services.AddAgentProvider(builder.Configuration);
    builder.Services.AddSingleton<ICoachingAgentRunner, CoachingAgentRunner>();
    builder.Services.AddSingleton<CoachingTurnService>();
}
builder.Services.AddHttpClient<JevDecisionClient>(client => client.Timeout = TimeSpan.FromSeconds(30));
builder.Services.AddSingleton<IAgentExecutor, AgentExecutor>();
builder.Services.AddOptions<CoachingAgentOptions>()
    .Bind(builder.Configuration.GetSection("CoachingAgent"));
builder.Services.AddSingleton<CoachingAgentDefinitionFactory>();
builder.Services.AddSingleton<ICoachingMoveRecorder, InMemoryCoachingMoveRecorder>();
builder.Services.AddProblemDetails();
builder.Services.AddSingleton<TimeProvider>(TimeProvider.System);
builder.Services.AddSingleton<SamplePracticeCatalog>();
builder.Services.AddSingleton<InMemoryAttemptStore>();
builder.Services.AddSingleton<InMemoryProbeRouteStore>();
builder.Services.AddSingleton<InMemoryScaffoldSessionStore>();
builder.Services.AddSingleton<ScaffoldSessionService>();
// Learner action log: Turso when PlaygroundEvents:Store is "Turso", in memory otherwise.
// The Turso store needs PlaygroundEvents:Source; a missing or malformed one stops startup.
builder.Services.AddSingleton<IValidateOptions<PlaygroundEventOptions>, PlaygroundEventOptionsValidator>();
builder.Services.AddOptions<PlaygroundEventOptions>()
    .Bind(builder.Configuration.GetSection(PlaygroundEventOptions.Section))
    .ValidateOnStart();
if (string.Equals(builder.Configuration["PlaygroundEvents:Store"], "Turso", StringComparison.OrdinalIgnoreCase))
{
    // A POST can advance the Turso session or commit a transaction. Replaying it can reuse an expired baton.
#pragma warning disable EXTEXP0001 // Opt out of the service defaults' automatic HTTP retries on this client.
    builder.Services.AddHttpClient<TursoConnectionFactory>(client => client.Timeout = TimeSpan.FromSeconds(30))
        .RemoveAllResilienceHandlers();
#pragma warning restore EXTEXP0001
    builder.Services.AddSingleton<IPlaygroundEventStore, TursoPlaygroundEventStore>();
}
else
{
    builder.Services.AddSingleton<IPlaygroundEventStore>(services => new InMemoryPlaygroundEventStore(
        services.GetRequiredService<TimeProvider>(),
        services.GetRequiredService<IOptions<PlaygroundEventOptions>>().Value.Source));
}
builder.Services.AddHostedService<PlaygroundEventRetentionService>();
builder.Services.AddRateLimiter(options =>
{
    options.RejectionStatusCode = StatusCodes.Status429TooManyRequests;
    options.AddPolicy(PlaygroundSessionEndpoints.StartRateLimitPolicy, context =>
    {
        int permits = context.RequestServices.GetRequiredService<IOptions<PlaygroundEventOptions>>().Value.SessionStartsPerMinute;
        return permits <= 0
            ? RateLimitPartition.GetNoLimiter("playground-session-start")
            : RateLimitPartition.GetFixedWindowLimiter("playground-session-start", _ => new FixedWindowRateLimiterOptions
            {
                PermitLimit = permits,
                Window = TimeSpan.FromMinutes(1),
                QueueLimit = 0,
            });
    });
});

builder.Services.AddOpenApi();
builder.Services.ConfigureHttpJsonOptions(options =>
{
    options.SerializerOptions.AllowOutOfOrderMetadataProperties = true;
    options.SerializerOptions.Converters.Add(
        new JsonStringEnumConverter(
            JsonNamingPolicy.CamelCase,
            allowIntegerValues: false));
});
builder.AddServiceDefaults();
builder.Services.AddOpenTelemetry()
    .WithTracing(tracing =>
        tracing.AddSource(AgentTelemetry.SourceName))
    .WithMetrics(metrics =>
        metrics.AddMeter(AgentTelemetry.SourceName));

var app = builder.Build();
// Configure the HTTP request pipeline.


if (app.Environment.IsDevelopment())
{
    app.MapOpenApi();
}
else
{
    app.UseExceptionHandler();
}
app.UseRateLimiter();
app.MapGet("/", () => "Hello World!");
app.MapGet("/health", () => Results.Ok("healthy"));
var api = app.MapGroup("/api");
if (aiEnabled)
{
    api.MapModels();
    api.MapAgents();
    api.MapJev();
    api.MapCoaching();
}
else
{
    app.Logger.LogWarning("AI is disabled by AI:Enabled configuration.");
    api.MapGet("/models", () => TypedResults.Ok(Array.Empty<TsiaCoach.WebApi.Response.FoundryDeploymentResponse>()));
    api.MapPost("/agent", AiDisabled);
    api.MapPost("/decisions", AiDisabled);
    api.MapPost("/attempts/{attemptId}/coach", AiDisabled);
}
api.MapRods();
api.MapBaseTenBlocks();
api.MapAlgebraTiles();
api.MapSampleQuestions();
api.MapPracticeItems(app.Services.GetRequiredService<SamplePracticeCatalog>());
api.MapAttempts(
    app.Services.GetRequiredService<SamplePracticeCatalog>(),
    app.Services.GetRequiredService<InMemoryAttemptStore>());
api.MapScaffolds(app.Services.GetRequiredService<SamplePracticeCatalog>());
api.MapScaffoldSessions(app.Services.GetRequiredService<ScaffoldSessionService>());
api.MapPlaygroundSessions();
app.Run();

static IResult AiDisabled() => Results.Problem(
    statusCode: StatusCodes.Status503ServiceUnavailable,
    title: "AI is disabled",
    detail: "Set AI:Enabled to true and configure an agent provider to enable AI calls.");

namespace TsiaCoach.WebApi
{
    public partial class Program;
}





/*using Azure;
using Azure.AI.OpenAI;
using Azure.Core;
using Azure.Core.Diagnostics;
using Azure.Identity;
using Microsoft.Agents.AI;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.Configuration;
using OpenAI.Chat;
using System;
using TsiaCoach;
using TsiaCoach.WebApi;
using TsiaCoach.WebApi.Agents;
using Anthropic.Foundry;
using static TsiaCoach.WebApi.Agents.Models;

Output.Title("Agent Framework: TsiaCoach");
Output.Separator();

using var listener = AzureEventSourceListener.CreateConsoleLogger();

IConfigurationRoot configuration = new ConfigurationBuilder().AddUserSecrets<Program>().Build();

using var appCts = new CancellationTokenSource();
Console.CancelKeyPress += (_, e) =>
{
    e.Cancel = true;
    appCts.Cancel();
};




string? endpoint = configuration["endpoint"];
if (string.IsNullOrWhiteSpace(endpoint))
{
    throw new InvalidOperationException("Endpoint is not configured.");
}
string? foundryResource=configuration["foundryResource"];

string? tenantId = configuration["tenantId"];
TokenCredential credential = new ChainedTokenCredential(
    new AzureCliCredential(new AzureCliCredentialOptions { TenantId = tenantId }),
    new EnvironmentCredential(),
    new InteractiveBrowserCredential(new InteractiveBrowserCredentialOptions
    {
        TenantId = tenantId,
        TokenCachePersistenceOptions = new TokenCachePersistenceOptions()
    })
);

const string Scope = "https://cognitiveservices.azure.com/.default";
try
{
    using var authCts = new CancellationTokenSource(TimeSpan.FromSeconds(60));
    AccessToken token = await credential.GetTokenAsync(
        new TokenRequestContext(new[] { Scope }),
        authCts.Token
    );

    Output.Green($"Auth OK, token expires {token.ExpiresOn:u}");
}
catch (OperationCanceledException)
{
    Output.Red("Auth timed out (interactive browser login probably never completed).");
    return;
}
catch (AuthenticationFailedException ex)
{
    Output.Red($"Auth failed: {ex.Message}");
    return;
}

if (foundryResource is null)
{
    Output.Red("No foundryResource found.");
    return;
}
FoundryTokenCredential? foundryTokenCredential = new FoundryTokenCredential(credential, foundryResource);

Console.Write("Enter instructions> ");
string instructions = Console.ReadLine() ?? "";

if (appCts.IsCancellationRequested)
{
    Output.Red("Canceled.");
    return;
}

var anthropicConfig = new AzureAnthropicModelConfig(foundryTokenCredential);
var azureOpenAiConfig = new AzureOpenAIConfig(new Uri(endpoint), credential);
ModelConfig config = new ModelConfig(azureOpenAiConfig, anthropicConfig);


ModelClient client = config.CreateModelClient() switch
{
    ModelClient created => created,

    AgentError error =>
        throw new InvalidOperationException(
            $"Failed to create model clients: {error}")
};

await Instructions.RunSample(client);


*/
