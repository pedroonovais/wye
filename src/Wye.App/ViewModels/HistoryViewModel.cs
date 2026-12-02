using System.Collections.ObjectModel;
using CommunityToolkit.Mvvm.ComponentModel;
using Wye.App.Services;
using Wye.Git;

namespace Wye.App.ViewModels;

/// <summary>Aba Histórico: lista de commits, arquivos do commit escolhido e o diff de cada arquivo.</summary>
public sealed partial class HistoryViewModel(GitOperationRunner runner, DiffViewModel diff, Func<GitRepository?> repository)
    : ObservableObject
{
    public ObservableCollection<CommitItemViewModel> Commits { get; } = [];
    public ObservableCollection<CommitFileItemViewModel> CommitFiles { get; } = [];

    [ObservableProperty] private CommitItemViewModel? _selectedCommit;
    [ObservableProperty] private CommitFileItemViewModel? _selectedCommitFile;

    public void Clear() => Commits.Clear();

    public async Task LoadHistoryAsync()
    {
        if (repository() is not { } repo)
        {
            return;
        }

        try
        {
            var selectedSha = SelectedCommit?.Model.Sha;
            var commits = await repo.GetCommitsAsync(limit: 200);
            Commits.Clear();
            foreach (var c in commits)
            {
                Commits.Add(new CommitItemViewModel(c));
            }

            SelectedCommit = Commits.FirstOrDefault(c => c.Model.Sha == selectedSha) ?? Commits.FirstOrDefault();
        }
        catch (GitException e)
        {
            runner.ErrorText = e.Message;
        }
    }

    partial void OnSelectedCommitChanged(CommitItemViewModel? value) => _ = LoadCommitFilesAsync(value);

    private async Task LoadCommitFilesAsync(CommitItemViewModel? commit)
    {
        CommitFiles.Clear();
        diff.Clear();
        if (repository() is not { } repo || commit is null)
        {
            return;
        }

        try
        {
            foreach (var f in await repo.GetCommitFilesAsync(commit.Model.Sha))
            {
                CommitFiles.Add(new CommitFileItemViewModel(f));
            }

            SelectedCommitFile = CommitFiles.FirstOrDefault();
        }
        catch (GitException e)
        {
            runner.ErrorText = e.Message;
        }
    }

    partial void OnSelectedCommitFileChanged(CommitFileItemViewModel? value) => _ = LoadCommitDiffAsync(value);

    private async Task LoadCommitDiffAsync(CommitFileItemViewModel? file)
    {
        if (repository() is not { } repo || file is null || SelectedCommit is not { } commit)
        {
            return;
        }

        var gen = diff.BeginLoad();
        try
        {
            var result = await repo.GetCommitFileDiffAsync(commit.Model.Sha, file.Model);
            if (diff.IsCurrent(gen))
            {
                diff.Show($"{file.Path}  @ {commit.ShortSha}", result);
            }
        }
        catch (GitException e)
        {
            runner.ErrorText = e.Message;
        }
    }
}
