using System.Collections.ObjectModel;
using System.ComponentModel;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Wye.App.Services;
using Wye.Core.Models;
using Wye.Git;

namespace Wye.App.ViewModels;

/// <summary>Aba Mudanças: arquivos alterados, stage por arquivo e por linha, diff do working tree e commit.</summary>
public sealed partial class ChangesViewModel : ObservableObject
{
    private readonly GitOperationRunner _runner;
    private readonly DiffViewModel _diff;
    private readonly BranchesViewModel _branches;
    private readonly Func<GitRepository?> _repository;

    public ChangesViewModel(GitOperationRunner runner, DiffViewModel diff, BranchesViewModel branches, Func<GitRepository?> repository)
    {
        _runner = runner;
        _diff = diff;
        _branches = branches;
        _repository = repository;
        Files.CollectionChanged += (_, _) =>
        {
            OnPropertyChanged(nameof(FilesSummary));
            OnPropertyChanged(nameof(IsClean));
        };
        diff.PropertyChanged += OnDiffChanged;
    }

    public ObservableCollection<FileItemViewModel> Files { get; } = [];

    [ObservableProperty] private FileItemViewModel? _selectedFile;
    [ObservableProperty] private bool _showStaged;

    /// <summary>Verdadeiro quando a aba Mudanças é a ativa (controlado pela janela).</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsClean))]
    private bool _isActive = true;

    [ObservableProperty]
    [NotifyCanExecuteChangedFor(nameof(CommitCommand))]
    private string _commitSummary = string.Empty;

    [ObservableProperty] private string _commitDescription = string.Empty;

    [ObservableProperty]
    [NotifyCanExecuteChangedFor(nameof(CommitCommand))]
    private int _stagedCount;

    public bool IsClean => _repository() is not null && IsActive && Files.Count == 0;

    public string FilesSummary => Files.Count switch
    {
        0 => "Nenhuma mudança",
        1 => "1 arquivo alterado",
        var n => $"{n} arquivos alterados",
    };

    public bool CanStageLines => IsActive && !ShowStaged && _diff.Current.Hunks.Count > 0;
    public bool CanUnstageLines => IsActive && ShowStaged && _diff.Current.Hunks.Count > 0;

    /// <summary>Avisa a view que o repositório aberto mudou (afeta <see cref="IsClean"/>).</summary>
    public void NotifyRepositoryChanged() => OnPropertyChanged(nameof(IsClean));

    private void OnDiffChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName == nameof(DiffViewModel.Current))
        {
            OnPropertyChanged(nameof(CanStageLines));
            OnPropertyChanged(nameof(CanUnstageLines));
        }
    }

    public void ApplyStatus(StatusResult status)
    {
        StagedCount = status.Files.Count(f => f.HasStagedChanges);

        var selectedPath = SelectedFile?.Path;
        Files.Clear();
        foreach (var f in status.Files.OrderBy(f => f.Path, StringComparer.OrdinalIgnoreCase))
        {
            Files.Add(new FileItemViewModel(f));
        }

        // Mantém o arquivo selecionado e recarrega o diff dele (o conteúdo pode ter mudado).
        var again = Files.FirstOrDefault(f => f.Path == selectedPath);
        if (again is not null)
        {
            SelectedFile = again;
        }
        else if (IsActive)
        {
            SelectedFile = null;
            _diff.Clear();
        }
    }

    public void Clear() => Files.Clear();

    // ------------------------------------------------------------------ stage

    [RelayCommand]
    private Task ToggleFileStageAsync(FileItemViewModel? item)
    {
        if (_repository() is not { } repo || item is null)
        {
            return Task.CompletedTask;
        }

        return item.StageState == true
            ? _runner.RunAsync(null, () => repo.UnstageFilesAsync([item.Path]))
            : _runner.RunAsync(null, () => repo.StageFilesAsync([item.Path]));
    }

    [RelayCommand]
    private Task StageAllAsync() =>
        _repository() is not { } repo || Files.Count == 0
            ? Task.CompletedTask
            : _runner.RunAsync(null, () => repo.StageFilesAsync(Files.Select(f => f.Path)));

    [RelayCommand]
    private Task UnstageAllAsync()
    {
        var staged = Files.Where(f => f.Model.HasStagedChanges).Select(f => f.Path).ToList();
        return _repository() is not { } repo || staged.Count == 0
            ? Task.CompletedTask
            : _runner.RunAsync(null, () => repo.UnstageFilesAsync(staged));
    }

    [RelayCommand]
    private Task StageSelectedLinesAsync()
    {
        var lines = SelectedLineIndexes();
        var diff = _diff.Current;
        return _repository() is not { } repo || lines.Count == 0
            ? Task.CompletedTask
            : _runner.RunAsync("Preparando linhas…", () => repo.StageLinesAsync(diff, lines));
    }

    [RelayCommand]
    private Task UnstageSelectedLinesAsync()
    {
        var lines = SelectedLineIndexes();
        var diff = _diff.Current;
        return _repository() is not { } repo || lines.Count == 0
            ? Task.CompletedTask
            : _runner.RunAsync("Removendo linhas do stage…", () => repo.UnstageLinesAsync(diff, lines));
    }

    private HashSet<int> SelectedLineIndexes() =>
        _diff.Lines.Where(l => l.IsSelected && l.IsChange).Select(l => l.Line.Index).ToHashSet();

    // ------------------------------------------------------------------ commit

    private bool CanCommit() => StagedCount > 0 && CommitSummary.Trim().Length > 0;

    [RelayCommand(CanExecute = nameof(CanCommit))]
    private async Task CommitAsync()
    {
        if (_repository() is not { } repo)
        {
            return;
        }

        var message = CommitSummary.Trim();
        if (CommitDescription.Trim().Length > 0)
        {
            message += "\n\n" + CommitDescription.Trim();
        }

        string? sha = null;
        await _runner.RunAsync("Fazendo commit…", async () =>
        {
            sha = await repo.CommitAsync(message);
            CommitSummary = string.Empty;
            CommitDescription = string.Empty;
        });

        if (sha is not null)
        {
            _runner.StatusText = $"Commit {sha[..7]} criado em {_branches.BranchName}";
        }
    }

    // ------------------------------------------------------------------ diff

    partial void OnSelectedFileChanged(FileItemViewModel? value)
    {
        if (value is null)
        {
            return;
        }

        // Ao escolher um arquivo, mostra o lado que tem mudanças (como o Desktop, que mostra o diff "útil").
        if (value.StageState == true && !ShowStaged)
        {
            ShowStaged = true; // dispara o carregamento
            return;
        }

        if (value.StageState == false && ShowStaged)
        {
            ShowStaged = false;
            return;
        }

        _ = LoadWorkingDiffAsync();
    }

    partial void OnShowStagedChanged(bool value) => _ = LoadWorkingDiffAsync();

    public async Task LoadWorkingDiffAsync()
    {
        if (_repository() is not { } repo || SelectedFile is not { } file || !IsActive)
        {
            return;
        }

        var gen = _diff.BeginLoad();
        try
        {
            var diff = await repo.GetWorkingDiffAsync(file.Model, ShowStaged);
            if (_diff.IsCurrent(gen))
            {
                _diff.Show(file.Path + (ShowStaged ? "  (preparado)" : "  (não preparado)"), diff);
            }
        }
        catch (GitException e)
        {
            _runner.ErrorText = e.Message;
        }
    }
}
