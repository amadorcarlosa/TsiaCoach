using System.Text.RegularExpressions;
using Microsoft.Extensions.Options;
using Turso.Serverless.Client;

namespace TsiaCoach.WebApi.PlaygroundEvents;

public sealed partial class PlaygroundEventOptions
{
    public const string Section = "PlaygroundEvents";
    public const int MaxSourceLength = 64;

    public string Store { get; set; } = "InMemory";

    /// <summary>
    /// Which app and environment writes the log, as <c>{app}-{environment}</c> (for example
    /// <c>tsiacoach-dev</c>). The Turso database is shared with other apps; each store writes this
    /// on its sessions and reads, appends to and deletes only sessions that carry it.
    /// Required with the Turso store. Server configuration only, never taken from a request.
    /// </summary>
    public string? Source { get; set; }

    public bool UsesTurso => string.Equals(Store, "Turso", StringComparison.OrdinalIgnoreCase);

    /// <summary>What is wrong with <paramref name="source"/> as a row label, or null when it is usable.</summary>
    public static string? SourceProblem(string? source) =>
        source is { Length: > 0 and <= MaxSourceLength } && SourceFormat().IsMatch(source)
            ? null
            : $"PlaygroundEvents:Source must be set with the Turso store: lowercase letters and digits in hyphen-separated parts (for example \"tsiacoach-dev\"), at most {MaxSourceLength} characters.";

    // \z, not $: $ would accept a trailing newline.
    [GeneratedRegex(@"^[a-z0-9]+(-[a-z0-9]+)*\z", RegexOptions.CultureInvariant)]
    private static partial Regex SourceFormat();

    /// <summary>Sessions older than this are deleted with their events. Zero or less keeps everything.</summary>
    public int RetentionDays { get; set; } = 180;

    public TimeSpan RetentionSweepInterval { get; set; } = TimeSpan.FromDays(1);

    /// <summary>Session starts allowed per minute across the API. Zero or less turns the limit off.</summary>
    public int SessionStartsPerMinute { get; set; } = 1_200;

    public TursoOptions Turso { get; set; } = new();
}

/// <summary>Fails startup when the Turso store has no usable <see cref="PlaygroundEventOptions.Source"/>.</summary>
public sealed class PlaygroundEventOptionsValidator : IValidateOptions<PlaygroundEventOptions>
{
    public ValidateOptionsResult Validate(string? name, PlaygroundEventOptions options) =>
        options.UsesTurso && PlaygroundEventOptions.SourceProblem(options.Source) is { } problem
            ? ValidateOptionsResult.Fail(problem)
            : ValidateOptionsResult.Success;
}

public sealed class TursoOptions
{
    public string? Url { get; set; }

    public string? AuthToken { get; set; }
}

public sealed class TursoConnectionFactory
{
    private readonly HttpClient http;
    private readonly TursoServerlessConnectionOptions connectionOptions;

    public TursoConnectionFactory(HttpClient http, IOptions<PlaygroundEventOptions> options)
    {
        this.http = http;
        TursoOptions turso = options.Value.Turso;
        if (!Uri.TryCreate(turso.Url?.Trim(), UriKind.Absolute, out Uri? url)
            || url.Scheme is not ("turso" or "libsql" or "https" or "http")
            || url.Host.Length == 0 || url.UserInfo.Length != 0 || url.Query.Length != 0 || url.Fragment.Length != 0)
        {
            throw new InvalidOperationException("PlaygroundEvents:Turso:Url must be a Turso database base URL.");
        }

        if (url.Scheme is "turso" or "libsql")
        {
            url = new UriBuilder(url) { Scheme = Uri.UriSchemeHttps, Port = url.Port }.Uri;
        }

        string? token = string.IsNullOrWhiteSpace(turso.AuthToken) ? null : turso.AuthToken.Trim();
        if (token is not null && url.Scheme == Uri.UriSchemeHttp && !url.IsLoopback)
        {
            throw new InvalidOperationException("Use HTTPS for a remote Turso database with an auth token.");
        }
        if (token is null && url.Host.EndsWith(".turso.io", StringComparison.OrdinalIgnoreCase))
        {
            throw new InvalidOperationException("Set PlaygroundEvents:Turso:AuthToken for the Turso Cloud database.");
        }

        connectionOptions = new TursoServerlessConnectionOptions
        {
            Url = url.AbsoluteUri.TrimEnd('/'),
            AuthToken = token,
            DefaultQueryTimeout = TimeSpan.FromSeconds(30),
        };
    }

    // A connection holds the server's transaction state. Each store operation gets its own.
    public TursoServerlessConnection CreateConnection() => new(connectionOptions, http);
}
