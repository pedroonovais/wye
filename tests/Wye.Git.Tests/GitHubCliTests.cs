namespace Wye.Git.Tests;

/// <summary>
/// Testes de integração da fronteira IGitHubCli/GitHubCli exercitando GhRunner como processo filho real
/// sobre scripts fake do `gh`.
/// </summary>
public sealed class GitHubCliTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "wye-gh-tests", Guid.NewGuid().ToString("N"));

    public GitHubCliTests() => Directory.CreateDirectory(_root);

    public void Dispose()
    {
        try
        {
            Directory.Delete(_root, recursive: true);
        }
        catch (IOException)
        {
        }
    }

    private string WriteFakeGh(string shBody)
    {
        if (OperatingSystem.IsWindows())
        {
            throw new PlatformNotSupportedException("Fake shell script helper requires Unix sh.");
        }

        var path = Path.Combine(_root, $"fake-gh-{Guid.NewGuid():N}.sh");
        File.WriteAllText(path, "#!/bin/sh\nset -eu\n" + shBody.ReplaceLineEndings("\n"));
        File.SetUnixFileMode(
            path,
            UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        return path;
    }

    [Fact]
    public async Task GetStatus_returns_NotInstalled_when_executable_cannot_be_found()
    {
        var cli = new GitHubCli(() => null);

        var status = await cli.GetStatusAsync();

        Assert.IsType<GitHubCliStatus.NotInstalled>(status);
    }

    [Fact]
    public async Task GetStatus_returns_NotAuthenticated_when_gh_api_user_fails()
    {
        if (OperatingSystem.IsWindows())
        {
            return;
        }

        var script = WriteFakeGh("""
            echo "To get started with GitHub CLI, please run:  gh auth login" >&2
            exit 4
            """);
        var cli = new GitHubCli(() => script);

        var status = await cli.GetStatusAsync();

        var unauth = Assert.IsType<GitHubCliStatus.NotAuthenticated>(status);
        Assert.Contains("gh auth login", unauth.Message);
    }

    [Fact]
    public async Task GetStatus_returns_user_sorted_orgs_and_git_protocol_with_prompts_disabled()
    {
        if (OperatingSystem.IsWindows())
        {
            return;
        }

        var envLog = Path.Combine(_root, "env.txt");
        var script = WriteFakeGh($$"""
            echo "PROMPT=${GH_PROMPT_DISABLED:-}" >> "{{envLog}}"
            if [ "$1" = "api" ] && [ "$2" = "user" ]; then
              echo '{"login":"pedroonovais","id":1}'
              exit 0
            fi
            if [ "$1" = "api" ] && [ "$2" = "user/orgs?per_page=100" ]; then
              echo '[{"login":"zeta-team"},{"login":"acme-corp"}]'
              exit 0
            fi
            if [ "$1" = "config" ] && [ "$2" = "get" ] && [ "$3" = "git_protocol" ]; then
              echo "ssh"
              exit 0
            fi
            echo "unexpected args: $*" >&2
            exit 1
            """);
        var cli = new GitHubCli(() => script);

        var status = await cli.GetStatusAsync();

        var auth = Assert.IsType<GitHubCliStatus.Authenticated>(status);
        Assert.Equal("pedroonovais", auth.UserLogin);
        Assert.Equal("ssh", auth.GitProtocol);
        Assert.Equal(
            [
                new GitHubOwner("pedroonovais", IsOrganization: false),
                new GitHubOwner("acme-corp", IsOrganization: true),
                new GitHubOwner("zeta-team", IsOrganization: true),
            ],
            auth.Owners);
        Assert.Contains("PROMPT=1", await File.ReadAllTextAsync(envLog));
    }

    [Fact]
    public async Task CreateRepository_posts_json_to_user_repos_and_picks_https_clone_url()
    {
        if (OperatingSystem.IsWindows())
        {
            return;
        }

        var argsLog = Path.Combine(_root, "args.txt");
        var stdinLog = Path.Combine(_root, "stdin.json");
        var script = WriteFakeGh($$"""
            printf '%s\n' "$@" > "{{argsLog}}"
            cat > "{{stdinLog}}"
            cat <<'EOF'
            {
              "full_name": "pedroonovais/lastro-controle-financeiro",
              "clone_url": "https://github.com/pedroonovais/lastro-controle-financeiro.git",
              "ssh_url": "git@github.com:pedroonovais/lastro-controle-financeiro.git",
              "html_url": "https://github.com/pedroonovais/lastro-controle-financeiro"
            }
            EOF
            """);
        var cli = new GitHubCli(() => script);

        var created = await cli.CreateRepositoryAsync(
            new GitHubCreateRepoRequest(
                Owner: "pedroonovais",
                IsOrganization: false,
                Name: "lastro-controle-financeiro",
                Description: "App @lastro {financeiro}",
                IsPrivate: true),
            gitProtocol: "https");

        Assert.Equal("pedroonovais/lastro-controle-financeiro", created.FullName);
        Assert.Equal("https://github.com/pedroonovais/lastro-controle-financeiro.git", created.PreferredRemoteUrl);
        Assert.Equal(
            ["api", "--method", "POST", "user/repos", "--input", "-"],
            await File.ReadAllLinesAsync(argsLog));

        using var sent = System.Text.Json.JsonDocument.Parse(await File.ReadAllTextAsync(stdinLog));
        Assert.Equal("lastro-controle-financeiro", sent.RootElement.GetProperty("name").GetString());
        Assert.Equal("App @lastro {financeiro}", sent.RootElement.GetProperty("description").GetString());
        Assert.True(sent.RootElement.GetProperty("private").GetBoolean());
    }

    [Fact]
    public async Task CreateRepository_posts_to_org_endpoint_and_picks_ssh_url()
    {
        if (OperatingSystem.IsWindows())
        {
            return;
        }

        var argsLog = Path.Combine(_root, "org-args.txt");
        var stdinLog = Path.Combine(_root, "org-stdin.json");
        var script = WriteFakeGh($$"""
            printf '%s\n' "$@" > "{{argsLog}}"
            cat > "{{stdinLog}}"
            cat <<'EOF'
            {
              "full_name": "acme-corp/wye-tools",
              "clone_url": "https://github.com/acme-corp/wye-tools.git",
              "ssh_url": "git@github.com:acme-corp/wye-tools.git",
              "html_url": "https://github.com/acme-corp/wye-tools"
            }
            EOF
            """);
        var cli = new GitHubCli(() => script);

        var created = await cli.CreateRepositoryAsync(
            new GitHubCreateRepoRequest(
                Owner: "acme-corp",
                IsOrganization: true,
                Name: "wye-tools",
                Description: "",
                IsPrivate: false),
            gitProtocol: "ssh");

        Assert.Equal("git@github.com:acme-corp/wye-tools.git", created.PreferredRemoteUrl);
        Assert.Equal(
            ["api", "--method", "POST", "orgs/acme-corp/repos", "--input", "-"],
            await File.ReadAllLinesAsync(argsLog));

        using var sent = System.Text.Json.JsonDocument.Parse(await File.ReadAllTextAsync(stdinLog));
        Assert.False(sent.RootElement.GetProperty("private").GetBoolean());
    }

    [Fact]
    public async Task CreateRepository_translates_422_duplicate_name_into_friendly_error()
    {
        if (OperatingSystem.IsWindows())
        {
            return;
        }

        var script = WriteFakeGh("""
            cat >/dev/null
            cat <<'EOF'
            {
              "message": "Repository creation failed.",
              "errors": [
                {
                  "resource": "Repository",
                  "code": "custom",
                  "field": "name",
                  "message": "name already exists on this account"
                }
              ]
            }
            EOF
            echo "gh: Repository creation failed. (HTTP 422)" >&2
            exit 1
            """);
        var cli = new GitHubCli(() => script);

        var ex = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            cli.CreateRepositoryAsync(
                new GitHubCreateRepoRequest("pedroonovais", false, "wye", "", true),
                gitProtocol: "https"));

        Assert.Contains("Já existe um repositório com esse nome", ex.Message);
    }
}
