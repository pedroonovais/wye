using System.Text.Json;

namespace Wye.Git;

public sealed record GitHubOwner(string Login, bool IsOrganization)
{
    public override string ToString() => IsOrganization ? $"{Login} (organização)" : Login;
}

public abstract record GitHubCliStatus
{
    public sealed record NotInstalled : GitHubCliStatus;

    public sealed record NotAuthenticated(string Message) : GitHubCliStatus;

    public sealed record Authenticated(
        string UserLogin,
        IReadOnlyList<GitHubOwner> Owners,
        string GitProtocol) : GitHubCliStatus;
}

public sealed record GitHubCreateRepoRequest(
    string Owner,
    bool IsOrganization,
    string Name,
    string Description,
    bool IsPrivate);

public sealed record GitHubCreatedRepo(
    string FullName,
    string CloneUrl,
    string SshUrl,
    string HtmlUrl,
    string PreferredRemoteUrl);

public interface IGitHubCli
{
    Task<GitHubCliStatus> GetStatusAsync(CancellationToken ct = default);

    Task<GitHubCreatedRepo> CreateRepositoryAsync(
        GitHubCreateRepoRequest request,
        string gitProtocol,
        CancellationToken ct = default);
}

/// <summary>
/// Integração com o GitHub via `gh` CLI instalado no sistema.
/// </summary>
public sealed class GitHubCli(Func<string?> findGh) : IGitHubCli
{
    private static readonly IReadOnlySet<int> AnyExitCodes = new HashSet<int>(Enumerable.Range(0, 256));

    public static GitHubCli CreateDefault() => new(GhLocator.FindGh);

    public async Task<GitHubCliStatus> GetStatusAsync(CancellationToken ct = default)
    {
        var ghPath = findGh();
        if (string.IsNullOrEmpty(ghPath) || !File.Exists(ghPath))
        {
            return new GitHubCliStatus.NotInstalled();
        }

        var runner = new GhRunner(ghPath);
        var userRes = await runner.RunAsync(["api", "user"], successExitCodes: AnyExitCodes, cancellationToken: ct);
        if (userRes.ExitCode != 0)
        {
            return new GitHubCliStatus.NotAuthenticated(
                "GitHub CLI não está autenticado. Execute 'gh auth login' no terminal ou use a aba URL manual.");
        }

        string? userLogin;
        using (var userDoc = JsonDocument.Parse(userRes.Stdout))
        {
            userLogin = userDoc.RootElement.TryGetProperty("login", out var loginProp)
                ? loginProp.GetString()
                : null;
        }

        if (string.IsNullOrWhiteSpace(userLogin))
        {
            return new GitHubCliStatus.NotAuthenticated(
                "Não foi possível identificar a conta autenticada no GitHub CLI. Execute 'gh auth login' ou use a aba URL manual.");
        }

        var owners = new List<GitHubOwner> { new(userLogin, IsOrganization: false) };

        var orgsRes = await runner.RunAsync(["api", "user/orgs?per_page=100"], successExitCodes: AnyExitCodes, cancellationToken: ct);
        if (orgsRes.ExitCode == 0 && !string.IsNullOrWhiteSpace(orgsRes.Stdout))
        {
            using var orgsDoc = JsonDocument.Parse(orgsRes.Stdout);
            if (orgsDoc.RootElement.ValueKind == JsonValueKind.Array)
            {
                var orgLogins = orgsDoc.RootElement
                    .EnumerateArray()
                    .Select(e => e.TryGetProperty("login", out var p) ? p.GetString() : null)
                    .Where(s => !string.IsNullOrWhiteSpace(s))
                    .Select(s => s!)
                    .OrderBy(s => s, StringComparer.OrdinalIgnoreCase);

                foreach (var org in orgLogins)
                {
                    owners.Add(new GitHubOwner(org, IsOrganization: true));
                }
            }
        }

        var protoRes = await runner.RunAsync(["config", "get", "git_protocol"], successExitCodes: AnyExitCodes, cancellationToken: ct);
        var proto = protoRes.ExitCode == 0 && string.Equals(protoRes.Stdout.Trim(), "ssh", StringComparison.OrdinalIgnoreCase)
            ? "ssh"
            : "https";

        return new GitHubCliStatus.Authenticated(userLogin, owners, proto);
    }

    public async Task<GitHubCreatedRepo> CreateRepositoryAsync(
        GitHubCreateRepoRequest request,
        string gitProtocol,
        CancellationToken ct = default)
    {
        var ghPath = findGh();
        if (string.IsNullOrEmpty(ghPath) || !File.Exists(ghPath))
        {
            throw new InvalidOperationException("GitHub CLI (gh) não foi encontrado no sistema.");
        }

        var endpoint = request.IsOrganization
            ? $"orgs/{Uri.EscapeDataString(request.Owner)}/repos"
            : "user/repos";

        var payload = JsonSerializer.Serialize(new Dictionary<string, object>
        {
            ["name"] = request.Name.Trim(),
            ["description"] = request.Description.Trim(),
            ["private"] = request.IsPrivate,
        });

        var runner = new GhRunner(ghPath);
        var res = await runner.RunAsync(
            ["api", "--method", "POST", endpoint, "--input", "-"],
            stdin: payload,
            successExitCodes: AnyExitCodes,
            cancellationToken: ct);

        if (res.ExitCode != 0)
        {
            throw new InvalidOperationException(FormatApiError(res));
        }

        using var doc = JsonDocument.Parse(res.Stdout);
        var root = doc.RootElement;
        var fullName = root.GetProperty("full_name").GetString() ?? $"{request.Owner}/{request.Name}";
        var cloneUrl = root.GetProperty("clone_url").GetString()
            ?? throw new InvalidOperationException("Resposta da API do GitHub não trouxe 'clone_url'.");
        var sshUrl = root.GetProperty("ssh_url").GetString() ?? cloneUrl;
        var htmlUrl = root.TryGetProperty("html_url", out var htmlProp) ? htmlProp.GetString() ?? cloneUrl : cloneUrl;

        var preferred = string.Equals(gitProtocol, "ssh", StringComparison.OrdinalIgnoreCase)
            ? sshUrl
            : cloneUrl;

        return new GitHubCreatedRepo(fullName, cloneUrl, sshUrl, htmlUrl, preferred);
    }

    private static string FormatApiError(GhResult res)
    {
        if (!string.IsNullOrWhiteSpace(res.Stdout))
        {
            try
            {
                using var doc = JsonDocument.Parse(res.Stdout);
                var root = doc.RootElement;
                var details = new List<string>();

                if (root.TryGetProperty("errors", out var errors) && errors.ValueKind == JsonValueKind.Array)
                {
                    foreach (var item in errors.EnumerateArray())
                    {
                        if (item.TryGetProperty("message", out var msgProp) && msgProp.GetString() is { Length: > 0 } errMsg)
                        {
                            if (errMsg.Contains("name already exists", StringComparison.OrdinalIgnoreCase))
                            {
                                return "Já existe um repositório com esse nome nessa conta ou organização.";
                            }

                            details.Add(errMsg);
                        }
                    }
                }

                var topMessage = root.TryGetProperty("message", out var topProp) ? topProp.GetString() : null;
                if (topMessage is not null && topMessage.Contains("name already exists", StringComparison.OrdinalIgnoreCase))
                {
                    return "Já existe um repositório com esse nome nessa conta ou organização.";
                }

                if (details.Count > 0)
                {
                    return topMessage is { Length: > 0 }
                        ? $"{topMessage} ({string.Join("; ", details)})"
                        : string.Join("; ", details);
                }

                if (topMessage is { Length: > 0 })
                {
                    return topMessage;
                }
            }
            catch (JsonException)
            {
                // segue para o stderr bruto
            }
        }

        var stderr = res.Stderr.Trim();
        return stderr.Length > 0 ? stderr : $"Falha ao criar repositório no GitHub (código {res.ExitCode}).";
    }
}
