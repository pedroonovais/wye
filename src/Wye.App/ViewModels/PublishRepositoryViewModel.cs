using System.Collections.ObjectModel;
using System.ComponentModel;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Wye.App.Services;
using Wye.Git;

namespace Wye.App.ViewModels;

/// <summary>
/// Modal "Publicar repositório": cria um repositório remoto no GitHub via `gh` CLI
/// (conta pessoal ou organização) ou conecta uma URL de remoto manual, registrando
/// `origin` e enviando a branch atual se já houver commits.
/// </summary>
public sealed partial class PublishRepositoryViewModel : ObservableObject
{
    private readonly GitOperationRunner _runner;
    private readonly Func<GitRepository?> _repository;
    private readonly Func<string?> _defaultRepositoryName;
    private readonly IGitHubCli _gitHub;
    private CancellationTokenSource? _loadCts;
    private string _gitProtocol = "https";

    public PublishRepositoryViewModel(
        GitOperationRunner runner,
        Func<GitRepository?> repository,
        Func<string?> repositoryName,
        IGitHubCli gitHub)
    {
        _runner = runner;
        _repository = repository;
        _defaultRepositoryName = repositoryName;
        _gitHub = gitHub;
        _runner.PropertyChanged += OnRunnerPropertyChanged;
    }

    public ObservableCollection<GitHubOwner> Owners { get; } = [];

    [ObservableProperty] private bool _isOpen;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsGitHubMode))]
    [NotifyCanExecuteChangedFor(nameof(ConfirmCommand))]
    private bool _isManualMode;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsAccountReady))]
    [NotifyPropertyChangedFor(nameof(HasAccountUnavailable))]
    [NotifyCanExecuteChangedFor(nameof(ConfirmCommand))]
    private bool _isLoadingAccount;

    [ObservableProperty]
    [NotifyCanExecuteChangedFor(nameof(ConfirmCommand))]
    [NotifyCanExecuteChangedFor(nameof(CancelCommand))]
    private bool _isCreatingRemote;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsAccountReady))]
    [NotifyPropertyChangedFor(nameof(HasAccountUnavailable))]
    [NotifyCanExecuteChangedFor(nameof(ConfirmCommand))]
    private string? _accountUnavailableMessage;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasModalError))]
    private string? _modalErrorText;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsAccountReady))]
    [NotifyCanExecuteChangedFor(nameof(ConfirmCommand))]
    private GitHubOwner? _selectedOwner;

    [ObservableProperty]
    [NotifyCanExecuteChangedFor(nameof(ConfirmCommand))]
    private string _repositoryName = string.Empty;

    [ObservableProperty] private string _description = string.Empty;
    [ObservableProperty] private bool _isPrivate = true;

    [ObservableProperty]
    [NotifyCanExecuteChangedFor(nameof(ConfirmCommand))]
    private string _remoteUrl = string.Empty;

    public bool IsGitHubMode => !IsManualMode;
    public bool HasModalError => !string.IsNullOrEmpty(ModalErrorText);
    public bool HasAccountUnavailable => !IsLoadingAccount && !string.IsNullOrEmpty(AccountUnavailableMessage);
    public bool IsAccountReady => !IsLoadingAccount && string.IsNullOrEmpty(AccountUnavailableMessage) && SelectedOwner is not null;

    partial void OnIsManualModeChanged(bool value) => ModalErrorText = null;
    partial void OnRepositoryNameChanged(string value) => ModalErrorText = null;
    partial void OnSelectedOwnerChanged(GitHubOwner? value) => ModalErrorText = null;
    partial void OnRemoteUrlChanged(string value) => ModalErrorText = null;

    private void OnRunnerPropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName is nameof(GitOperationRunner.IsBusy) or nameof(GitOperationRunner.IsIdle))
        {
            ConfirmCommand.NotifyCanExecuteChanged();
        }
    }

    /// <summary>Fecha o modal imediatamente (ex.: ao trocar de repositório na janela principal).</summary>
    public void Close()
    {
        _loadCts?.Cancel();
        _loadCts?.Dispose();
        _loadCts = null;
        IsLoadingAccount = false;
        IsCreatingRemote = false;
        ModalErrorText = null;
        IsOpen = false;
    }

    [RelayCommand]
    private async Task OpenAsync()
    {
        if (_repository() is null)
        {
            return;
        }

        _loadCts?.Cancel();
        _loadCts?.Dispose();
        var cts = new CancellationTokenSource();
        _loadCts = cts;

        RepositoryName = _defaultRepositoryName() ?? string.Empty;
        Description = string.Empty;
        IsPrivate = true;
        RemoteUrl = string.Empty;
        IsManualMode = false;
        ModalErrorText = null;
        AccountUnavailableMessage = null;
        Owners.Clear();
        SelectedOwner = null;
        _gitProtocol = "https";
        IsLoadingAccount = true;
        IsOpen = true;

        try
        {
            var status = await _gitHub.GetStatusAsync(cts.Token);
            if (cts.IsCancellationRequested || !IsOpen)
            {
                return;
            }

            switch (status)
            {
                case GitHubCliStatus.NotInstalled:
                    AccountUnavailableMessage =
                        "GitHub CLI (gh) não foi encontrado no sistema. Instale o gh e execute 'gh auth login', ou publique usando uma URL manual.";
                    break;
                case GitHubCliStatus.NotAuthenticated unauth:
                    AccountUnavailableMessage = unauth.Message;
                    break;
                case GitHubCliStatus.Authenticated auth:
                    _gitProtocol = auth.GitProtocol;
                    foreach (var owner in auth.Owners)
                    {
                        Owners.Add(owner);
                    }

                    SelectedOwner = Owners.FirstOrDefault();
                    break;
            }
        }
        catch (OperationCanceledException)
        {
        }
        catch (Exception ex) when (ex is GhException or InvalidOperationException or IOException)
        {
            if (!cts.IsCancellationRequested && IsOpen)
            {
                AccountUnavailableMessage = ex.Message;
            }
        }
        finally
        {
            if (_loadCts == cts)
            {
                IsLoadingAccount = false;
            }
        }
    }

    [RelayCommand]
    private void SelectGitHubMode() => IsManualMode = false;

    [RelayCommand]
    private void SelectManualMode() => IsManualMode = true;

    private bool CanCancel() => !IsCreatingRemote;

    [RelayCommand(CanExecute = nameof(CanCancel))]
    private void Cancel() => Close();

    private bool CanConfirm()
    {
        if (IsCreatingRemote || !_runner.IsIdle)
        {
            return false;
        }

        return IsManualMode
            ? !string.IsNullOrWhiteSpace(RemoteUrl)
            : IsAccountReady && !string.IsNullOrWhiteSpace(RepositoryName);
    }

    [RelayCommand(CanExecute = nameof(CanConfirm))]
    private async Task ConfirmAsync()
    {
        if (_repository() is not { } repo)
        {
            Close();
            return;
        }

        if ((await repo.GetRemotesAsync()).Count > 0)
        {
            Close();
            await _runner.RunAsync(null, () => Task.CompletedTask);
            return;
        }

        string remoteUrl;
        if (IsManualMode)
        {
            remoteUrl = RemoteUrl.Trim();
        }
        else
        {
            if (SelectedOwner is not { } owner)
            {
                return;
            }

            IsCreatingRemote = true;
            ModalErrorText = null;
            try
            {
                var created = await _gitHub.CreateRepositoryAsync(
                    new GitHubCreateRepoRequest(
                        owner.Login,
                        owner.IsOrganization,
                        RepositoryName.Trim(),
                        Description.Trim(),
                        IsPrivate),
                    _gitProtocol);
                remoteUrl = created.PreferredRemoteUrl;
            }
            catch (Exception ex) when (ex is GhException or InvalidOperationException or IOException)
            {
                ModalErrorText = ex.Message;
                return;
            }
            finally
            {
                IsCreatingRemote = false;
            }
        }

        Close();

        await _runner.RunAsync("Publicando repositório…", async progress =>
        {
            await repo.AddRemoteAsync("origin", remoteUrl);
            var status = await repo.GetStatusAsync();
            if (!status.Branch.IsUnborn && !status.Branch.IsDetached)
            {
                await repo.PushAsync(progress);
            }
        });
    }
}
