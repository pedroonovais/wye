using System.Collections.ObjectModel;
using Avalonia.Threading;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Wye.App.Services;
using Wye.Data;
using Wye.Git;

namespace Wye.App.ViewModels;

/// <summary>
/// Casca da janela principal: repositórios, abas, watcher/fetcher e a atualização que distribui o
/// resultado para os painéis (<see cref="Changes"/>, <see cref="History"/>, <see cref="Branches"/>).
/// Faz o papel que no GitHub Desktop é dividido entre Dispatcher (ui/dispatcher/dispatcher.ts) e
/// AppStore (lib/stores/app-store.ts). Toda operação git passa por <see cref="Runner"/>.
/// </summary>
public sealed partial class MainWindowViewModel : ObservableObject, IDisposable
{
    private readonly RepositoryStore _store;
    private GitRunner? _git;
    private GitRepository? _repo;
    private RepositoryWatcher? _watcher;
    private BackgroundFetcher? _fetcher;
    private int _refreshGeneration;

    public MainWindowViewModel(RepositoryStore store, IGitHubCli? gitHub = null)
    {
        _store = store;
        Runner = new GitOperationRunner(RefreshAsync);
        Diff = new DiffViewModel();
        Branches = new BranchesViewModel(Runner, () => _repo);
        History = new HistoryViewModel(Runner, Diff, () => _repo);
        Changes = new ChangesViewModel(Runner, Diff, Branches, () => _repo);
        Publish = new PublishRepositoryViewModel(
            Runner,
            () => _repo,
            () => SelectedRepository?.Name,
            gitHub ?? GitHubCli.CreateDefault());
    }

    /// <summary>Fornecido pela View: abre o seletor de pastas do sistema.</summary>
    public Func<Task<string?>>? PickFolder { get; set; }

    public GitOperationRunner Runner { get; }
    public DiffViewModel Diff { get; }
    public ChangesViewModel Changes { get; }
    public HistoryViewModel History { get; }
    public BranchesViewModel Branches { get; }
    public PublishRepositoryViewModel Publish { get; }

    public ObservableCollection<SavedRepository> Repositories { get; } = [];

    [ObservableProperty] private SavedRepository? _selectedRepository;
    [ObservableProperty] private int _selectedTabIndex;

    public bool HasRepository => _repo is not null;
    public bool HasNoRepository => _repo is null;
    public string RepositoryName => SelectedRepository?.Name ?? "Nenhum";
    public string WindowTitle => SelectedRepository is { } r ? $"{r.Name} — wye" : "wye";
    public bool IsChangesTab => SelectedTabIndex == 0;

    // ------------------------------------------------------------------ inicialização

    public async Task InitializeAsync()
    {
        try
        {
            _git = await GitLocator.CreateRunnerAsync();
            Runner.StatusText = $"Usando git em {_git.GitPath}";
        }
        catch (InvalidOperationException e)
        {
            Runner.ErrorText = e.Message;
            return;
        }

        foreach (var r in _store.GetAll())
        {
            Repositories.Add(r);
        }

        var lastPath = _store.GetSetting("last-repository");
        SelectedRepository = Repositories.FirstOrDefault(r => r.Path == lastPath) ?? Repositories.FirstOrDefault();
    }

    partial void OnSelectedRepositoryChanged(SavedRepository? value) => _ = OpenRepositoryAsync(value);

    private async Task OpenRepositoryAsync(SavedRepository? saved)
    {
        _watcher?.Dispose();
        _fetcher?.Dispose();
        _watcher = null;
        _fetcher = null;
        _repo = null;
        Publish.Close();
        Diff.Clear();
        Changes.Clear();
        History.Clear();
        Branches.Clear();
        NotifyRepositoryChanged();

        if (saved is null || _git is null)
        {
            return;
        }

        if (await GitRepository.FindRootAsync(_git, saved.Path) is null)
        {
            Runner.ErrorText = $"'{saved.Path}' não existe mais ou não é um repositório git.";
            return;
        }

        _repo = new GitRepository(_git, saved.Path);
        _store.Touch(saved.Id);
        _store.SetSetting("last-repository", saved.Path);
        NotifyRepositoryChanged();

        _watcher = new RepositoryWatcher(saved.Path);
        _watcher.Changed += () => Dispatcher.UIThread.Post(() => _ = RefreshAsync());
        _fetcher = new BackgroundFetcher(async ct =>
        {
            var repo = _repo;
            if (repo is not null && (await repo.GetRemotesAsync(ct)).Count > 0)
            {
                await repo.FetchAsync(null, null, ct);
                await Dispatcher.UIThread.InvokeAsync(RefreshAsync);
            }
        });

        await RefreshAsync();
    }

    private void NotifyRepositoryChanged()
    {
        OnPropertyChanged(nameof(HasRepository));
        OnPropertyChanged(nameof(HasNoRepository));
        OnPropertyChanged(nameof(RepositoryName));
        OnPropertyChanged(nameof(WindowTitle));
        Changes.NotifyRepositoryChanged();
    }

    // ------------------------------------------------------------------ atualização

    [RelayCommand]
    private async Task RefreshAsync()
    {
        var repo = _repo;
        if (repo is null)
        {
            return;
        }

        var generation = ++_refreshGeneration;
        try
        {
            var statusTask = repo.GetStatusAsync();
            var branchesTask = repo.GetBranchesAsync();
            var remotesTask = repo.GetRemotesAsync();
            await Task.WhenAll(statusTask, branchesTask, remotesTask);

            if (generation != _refreshGeneration || repo != _repo)
            {
                return; // chegou uma atualização mais nova
            }

            Branches.ApplyStatus(statusTask.Result.Branch);
            Changes.ApplyStatus(statusTask.Result);
            Branches.ApplyBranches(branchesTask.Result, statusTask.Result.Branch.Head);
            Branches.HasRemote = remotesTask.Result.Count > 0;

            if (SelectedTabIndex == 1)
            {
                await History.LoadHistoryAsync();
            }
        }
        catch (Exception e) when (e is GitException or IOException or InvalidOperationException)
        {
            Runner.ErrorText = e.Message;
        }
    }

    partial void OnSelectedTabIndexChanged(int value)
    {
        OnPropertyChanged(nameof(IsChangesTab));
        Changes.IsActive = value == 0;
        Diff.Clear();
        if (value == 1)
        {
            _ = History.LoadHistoryAsync();
        }
        else
        {
            _ = Changes.LoadWorkingDiffAsync();
        }
    }

    // ------------------------------------------------------------------ repositórios

    private async Task<(GitRunner Git, string Folder)?> PickRepositoryFolderAsync() =>
        _git is { } git && PickFolder is not null && await PickFolder() is { } folder ? (git, folder) : null;

    [RelayCommand]
    private async Task AddRepositoryAsync()
    {
        if (await PickRepositoryFolderAsync() is not (GitRunner git, string folder))
        {
            return;
        }

        var root = await GitRepository.FindRootAsync(git, folder);
        if (root is null)
        {
            Runner.ErrorText = $"'{folder}' não é um repositório git. Use \"Criar repositório\" para inicializar um.";
            return;
        }

        AddAndSelect(root);
    }

    [RelayCommand]
    private async Task CreateRepositoryAsync()
    {
        if (await PickRepositoryFolderAsync() is not (GitRunner git, string folder))
        {
            return;
        }

        await Runner.RunAsync("Criando repositório…", async () =>
        {
            if (await GitRepository.FindRootAsync(git, folder) is { } existing)
            {
                AddAndSelect(existing);
                return;
            }

            await GitRepository.InitAsync(git, folder);
            AddAndSelect(folder);
        });
    }

    private void AddAndSelect(string path)
    {
        var saved = _store.Add(path);
        var existing = Repositories.FirstOrDefault(r => r.Id == saved.Id);
        if (existing is null)
        {
            existing = saved;
            var index = Repositories.TakeWhile(r => string.Compare(r.Name, saved.Name, StringComparison.OrdinalIgnoreCase) < 0).Count();
            Repositories.Insert(index, saved);
        }

        SelectedRepository = existing;
    }

    [RelayCommand]
    private void RemoveRepository()
    {
        if (SelectedRepository is not { } r)
        {
            return;
        }

        // Só tira da lista; nunca apaga arquivos do disco.
        _store.Remove(r.Id);
        Repositories.Remove(r);
        SelectedRepository = Repositories.FirstOrDefault();
    }

    public void Dispose()
    {
        _watcher?.Dispose();
        _fetcher?.Dispose();
    }
}
