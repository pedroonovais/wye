using Avalonia;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Headless.XUnit;
using Avalonia.Styling;
using Avalonia.Threading;
using Wye.App.ViewModels;
using Wye.App.Views;
using Wye.Data;
using Wye.Git;

namespace Wye.App.Tests;

public sealed class PublishRepositoryTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "wye-publish-ui", Guid.NewGuid().ToString("N"));

    private static string ShotsDir =>
        Environment.GetEnvironmentVariable("WYE_SCREENSHOTS") is { Length: > 0 } d
            ? d
            : Path.Combine(AppContext.BaseDirectory, "screenshots");

    public void Dispose()
    {
        try
        {
            Directory.Delete(_root, recursive: true);
        }
        catch (IOException)
        {
        }
        catch (UnauthorizedAccessException)
        {
        }
    }

    private static async Task WaitUntil(Func<bool> condition, string what)
    {
        var deadline = DateTime.UtcNow.AddSeconds(15);
        while (!condition())
        {
            if (DateTime.UtcNow > deadline)
            {
                throw new TimeoutException($"Tempo esgotado esperando: {what}");
            }

            Dispatcher.UIThread.RunJobs();
            await Task.Delay(25);
        }

        Dispatcher.UIThread.RunJobs();
    }

    private static void Save(MainWindow window, string name)
    {
        Directory.CreateDirectory(ShotsDir);
        Dispatcher.UIThread.RunJobs();
        AvaloniaHeadlessPlatform.ForceRenderTimerTick();
        window.CaptureRenderedFrame()?.Save(Path.Combine(ShotsDir, name));
    }

    private async Task<(GitRunner Git, GitRepository Repo, string RepoPath)> CreateLocalRepoAsync(
        string folderName,
        bool withInitialCommit)
    {
        var git = await GitLocator.CreateRunnerAsync();
        var repoPath = Path.Combine(_root, folderName);
        var repo = await GitRepository.InitAsync(git, repoPath);
        foreach (var (k, v) in new[]
                 {
                     ("user.name", "Demo"),
                     ("user.email", "demo@example.com"),
                     ("commit.gpgsign", "false"),
                     ("core.hooksPath", "/dev/null"),
                 })
        {
            await git.RunAsync(repoPath, ["config", k, v]);
        }

        await File.WriteAllTextAsync(Path.Combine(repoPath, "README.md"), "# Lastro\n");
        if (withInitialCommit)
        {
            await repo.StageFilesAsync(["README.md"]);
            await repo.CommitAsync("init repo");
        }

        return (git, repo, repoPath);
    }

    private sealed class FakeGitHubCli : IGitHubCli
    {
        public Func<CancellationToken, Task<GitHubCliStatus>> OnGetStatus { get; init; } =
            _ => Task.FromResult<GitHubCliStatus>(new GitHubCliStatus.Authenticated(
                "pedroonovais",
                [
                    new GitHubOwner("pedroonovais", IsOrganization: false),
                    new GitHubOwner("acme-corp", IsOrganization: true),
                ],
                "https"));

        public Func<GitHubCreateRepoRequest, string, CancellationToken, Task<GitHubCreatedRepo>>? OnCreate { get; init; }

        public GitHubCreateRepoRequest? LastRequest { get; private set; }
        public string? LastProtocol { get; private set; }

        public Task<GitHubCliStatus> GetStatusAsync(CancellationToken ct = default) => OnGetStatus(ct);

        public Task<GitHubCreatedRepo> CreateRepositoryAsync(
            GitHubCreateRepoRequest request,
            string gitProtocol,
            CancellationToken ct = default)
        {
            LastRequest = request;
            LastProtocol = gitProtocol;
            if (OnCreate is null)
            {
                throw new InvalidOperationException("OnCreate não configurado no FakeGitHubCli.");
            }

            return OnCreate(request, gitProtocol, ct);
        }
    }

    [AvaloniaFact]
    public async Task Publishes_local_repository_with_initial_commit_to_GitHub_and_pushes_main()
    {
        var (git, _, repoPath) = await CreateLocalRepoAsync("lastro-demo", withInitialCommit: true);
        var bareRemote = Path.Combine(_root, "github-remote.git");

        var fakeGh = new FakeGitHubCli
        {
            OnCreate = async (req, _, ct) =>
            {
                await git.RunAsync(_root, ["init", "--bare", "-b", "main", bareRemote], cancellationToken: ct);
                return new GitHubCreatedRepo(
                    $"{req.Owner}/{req.Name}",
                    bareRemote,
                    bareRemote,
                    $"https://github.com/{req.Owner}/{req.Name}",
                    bareRemote);
            },
        };

        var store = new RepositoryStore(Path.Combine(_root, "wye.db"));
        store.Add(repoPath);
        var vm = new MainWindowViewModel(store, fakeGh);
        var window = new MainWindow { DataContext = vm, Width = 1280, Height = 800 };
        window.Show();

        await vm.InitializeAsync();
        await WaitUntil(() => vm.Branches.BranchName == "main" && vm.Runner.IsIdle, "repositório carregado sem remoto");

        var publishBtn = window.FindControl<Button>("PublishRepositoryButton")!;
        var remoteActions = window.FindControl<StackPanel>("RemoteActionsPanel")!;
        Assert.False(vm.Branches.HasRemote);
        Assert.True(publishBtn.IsVisible);
        Assert.False(remoteActions.IsVisible);

        await vm.Publish.OpenCommand.ExecuteAsync(null);
        await WaitUntil(() => vm.Publish.IsOpen && vm.Publish.IsAccountReady, "modal aberto com conta pronta");

        Assert.Equal("lastro-demo", vm.Publish.RepositoryName);
        Assert.True(vm.Publish.IsPrivate);
        Assert.Equal("pedroonovais", vm.Publish.SelectedOwner?.Login);
        Assert.Equal(2, vm.Publish.Owners.Count);

        vm.Publish.Description = "Controle financeiro pessoal";
        Save(window, "5-publish-modal.png");
        Application.Current!.RequestedThemeVariant = ThemeVariant.Dark;
        Save(window, "5-publish-modal-dark.png");
        Application.Current.RequestedThemeVariant = ThemeVariant.Default;

        Assert.True(vm.Publish.ConfirmCommand.CanExecute(null));
        await vm.Publish.ConfirmCommand.ExecuteAsync(null);
        await WaitUntil(() => !vm.Publish.IsOpen && vm.Branches.HasRemote && vm.Branches.HasUpstream && vm.Runner.IsIdle,
            "repositório publicado e branch sincronizada");

        Assert.Null(vm.Runner.ErrorText);
        Assert.Equal(0, vm.Branches.Ahead);
        Assert.False(publishBtn.IsVisible);
        Assert.True(remoteActions.IsVisible);

        Assert.NotNull(fakeGh.LastRequest);
        Assert.Equal("pedroonovais", fakeGh.LastRequest!.Owner);
        Assert.False(fakeGh.LastRequest.IsOrganization);
        Assert.Equal("lastro-demo", fakeGh.LastRequest.Name);
        Assert.Equal("Controle financeiro pessoal", fakeGh.LastRequest.Description);
        Assert.True(fakeGh.LastRequest.IsPrivate);

        var remoteLog = (await git.RunAsync(bareRemote, ["log", "--oneline", "-n", "1"])).Stdout;
        Assert.Contains("init repo", remoteLog);

        window.Close();
        vm.Dispose();
    }

    [AvaloniaFact]
    public async Task Publishes_via_manual_remote_url_and_pushes_initial_commit()
    {
        var (git, _, repoPath) = await CreateLocalRepoAsync("manual-demo", withInitialCommit: true);
        var bareRemote = Path.Combine(_root, "manual-remote.git");
        await git.RunAsync(_root, ["init", "--bare", "-b", "main", bareRemote]);

        var store = new RepositoryStore(Path.Combine(_root, "wye.db"));
        store.Add(repoPath);
        var vm = new MainWindowViewModel(store, new FakeGitHubCli());
        var window = new MainWindow { DataContext = vm, Width = 1280, Height = 800 };
        window.Show();

        await vm.InitializeAsync();
        await WaitUntil(() => vm.Branches.BranchName == "main" && vm.Runner.IsIdle, "repositório carregado");

        await vm.Publish.OpenCommand.ExecuteAsync(null);
        await WaitUntil(() => vm.Publish.IsOpen && vm.Publish.IsAccountReady, "modal aberto");

        vm.Publish.SelectManualModeCommand.Execute(null);
        Assert.True(vm.Publish.IsManualMode);
        Assert.False(vm.Publish.ConfirmCommand.CanExecute(null));

        vm.Publish.RemoteUrl = bareRemote;
        Assert.True(vm.Publish.ConfirmCommand.CanExecute(null));

        await vm.Publish.ConfirmCommand.ExecuteAsync(null);
        await WaitUntil(() => !vm.Publish.IsOpen && vm.Branches.HasRemote && vm.Branches.HasUpstream && vm.Runner.IsIdle,
            "remoto manual adicionado e branch publicada");

        Assert.Null(vm.Runner.ErrorText);
        var remoteLog = (await git.RunAsync(bareRemote, ["log", "--oneline", "-n", "1"])).Stdout;
        Assert.Contains("init repo", remoteLog);

        window.Close();
        vm.Dispose();
    }

    [AvaloniaFact]
    public async Task Publishes_unborn_repository_configuring_origin_without_push_error()
    {
        var (git, repo, repoPath) = await CreateLocalRepoAsync("unborn-demo", withInitialCommit: false);
        var bareRemote = Path.Combine(_root, "unborn-remote.git");

        var fakeGh = new FakeGitHubCli
        {
            OnCreate = async (req, _, ct) =>
            {
                await git.RunAsync(_root, ["init", "--bare", "-b", "main", bareRemote], cancellationToken: ct);
                return new GitHubCreatedRepo(
                    $"{req.Owner}/{req.Name}",
                    bareRemote,
                    bareRemote,
                    $"https://github.com/{req.Owner}/{req.Name}",
                    bareRemote);
            },
        };

        var store = new RepositoryStore(Path.Combine(_root, "wye.db"));
        store.Add(repoPath);
        var vm = new MainWindowViewModel(store, fakeGh);
        var window = new MainWindow { DataContext = vm, Width = 1280, Height = 800 };
        window.Show();

        await vm.InitializeAsync();
        await WaitUntil(() => vm.Changes.Files.Count == 1 && vm.Runner.IsIdle, "repositório sem commit carregado");

        await vm.Publish.OpenCommand.ExecuteAsync(null);
        await WaitUntil(() => vm.Publish.IsOpen && vm.Publish.IsAccountReady, "modal aberto");

        // Escolhe a organização para validar também o envio como IsOrganization = true.
        vm.Publish.SelectedOwner = vm.Publish.Owners.Single(o => o.IsOrganization);
        vm.Publish.IsPrivate = false;

        await vm.Publish.ConfirmCommand.ExecuteAsync(null);
        await WaitUntil(() => !vm.Publish.IsOpen && vm.Branches.HasRemote && vm.Runner.IsIdle,
            "origin configurado em repositório unborn");

        Assert.Null(vm.Runner.ErrorText);
        Assert.False(vm.Branches.HasUpstream);
        Assert.Equal("acme-corp", fakeGh.LastRequest?.Owner);
        Assert.True(fakeGh.LastRequest?.IsOrganization);
        Assert.False(fakeGh.LastRequest?.IsPrivate);

        var remotes = await repo.GetRemotesAsync();
        Assert.Equal(bareRemote, Assert.Single(remotes).FetchUrl);

        window.Close();
        vm.Dispose();
    }

    [AvaloniaFact]
    public async Task Keeps_modal_open_on_GitHub_error_without_touching_remotes_and_recovers_after_rename()
    {
        var (git, repo, repoPath) = await CreateLocalRepoAsync("wye", withInitialCommit: true);
        var bareRemote = Path.Combine(_root, "recovered-remote.git");

        var attempts = 0;
        var fakeGh = new FakeGitHubCli
        {
            OnCreate = async (req, _, ct) =>
            {
                attempts++;
                if (req.Name == "wye")
                {
                    throw new InvalidOperationException("Já existe um repositório com esse nome nessa conta ou organização.");
                }

                await git.RunAsync(_root, ["init", "--bare", "-b", "main", bareRemote], cancellationToken: ct);
                return new GitHubCreatedRepo(
                    $"{req.Owner}/{req.Name}",
                    bareRemote,
                    bareRemote,
                    $"https://github.com/{req.Owner}/{req.Name}",
                    bareRemote);
            },
        };

        var store = new RepositoryStore(Path.Combine(_root, "wye.db"));
        store.Add(repoPath);
        var vm = new MainWindowViewModel(store, fakeGh);
        var window = new MainWindow { DataContext = vm, Width = 1280, Height = 800 };
        window.Show();

        await vm.InitializeAsync();
        await WaitUntil(() => vm.Branches.BranchName == "main" && vm.Runner.IsIdle, "repositório carregado");

        await vm.Publish.OpenCommand.ExecuteAsync(null);
        await WaitUntil(() => vm.Publish.IsOpen && vm.Publish.IsAccountReady, "modal aberto");

        await vm.Publish.ConfirmCommand.ExecuteAsync(null);

        Assert.Equal(1, attempts);
        Assert.True(vm.Publish.IsOpen);
        Assert.True(vm.Publish.HasModalError);
        Assert.Contains("Já existe um repositório com esse nome", vm.Publish.ModalErrorText);
        Assert.Empty(await repo.GetRemotesAsync());

        // Ao editar o nome, o aviso antigo desaparece e a nova confirmação conclui a publicação.
        vm.Publish.RepositoryName = "wye-novo";
        Assert.False(vm.Publish.HasModalError);

        await vm.Publish.ConfirmCommand.ExecuteAsync(null);
        await WaitUntil(() => !vm.Publish.IsOpen && vm.Branches.HasRemote && vm.Branches.HasUpstream && vm.Runner.IsIdle,
            "publicação concluída após renomear");

        Assert.Equal(2, attempts);
        Assert.Null(vm.Runner.ErrorText);

        window.Close();
        vm.Dispose();
    }

    [AvaloniaFact]
    public async Task Shows_guidance_when_gh_is_not_authenticated_and_allows_fallback_to_manual_url()
    {
        var (git, _, repoPath) = await CreateLocalRepoAsync("fallback-demo", withInitialCommit: true);
        var bareRemote = Path.Combine(_root, "fallback-remote.git");
        await git.RunAsync(_root, ["init", "--bare", "-b", "main", bareRemote]);

        var fakeGh = new FakeGitHubCli
        {
            OnGetStatus = _ => Task.FromResult<GitHubCliStatus>(
                new GitHubCliStatus.NotAuthenticated("Execute 'gh auth login' no terminal.")),
        };

        var store = new RepositoryStore(Path.Combine(_root, "wye.db"));
        store.Add(repoPath);
        var vm = new MainWindowViewModel(store, fakeGh);
        var window = new MainWindow { DataContext = vm, Width = 1280, Height = 800 };
        window.Show();

        await vm.InitializeAsync();
        await WaitUntil(() => vm.Branches.BranchName == "main" && vm.Runner.IsIdle, "repositório carregado");

        await vm.Publish.OpenCommand.ExecuteAsync(null);
        await WaitUntil(() => vm.Publish.IsOpen && vm.Publish.HasAccountUnavailable, "orientação exibida");

        Assert.False(vm.Publish.IsAccountReady);
        Assert.False(vm.Publish.ConfirmCommand.CanExecute(null));
        Assert.Contains("gh auth login", vm.Publish.AccountUnavailableMessage);

        var useManualBtn = window.FindControl<Button>("UseManualUrlButton")!;
        Assert.True(useManualBtn.IsVisible);

        vm.Publish.SelectManualModeCommand.Execute(null);
        vm.Publish.RemoteUrl = bareRemote;
        Assert.True(vm.Publish.ConfirmCommand.CanExecute(null));

        await vm.Publish.ConfirmCommand.ExecuteAsync(null);
        await WaitUntil(() => !vm.Publish.IsOpen && vm.Branches.HasRemote && vm.Branches.HasUpstream && vm.Runner.IsIdle,
            "publicado via fallback manual");

        Assert.Null(vm.Runner.ErrorText);

        window.Close();
        vm.Dispose();
    }
}
