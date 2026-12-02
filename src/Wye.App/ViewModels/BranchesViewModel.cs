using System.Collections.ObjectModel;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Wye.App.Services;
using Wye.Core.Models;
using Wye.Git;

namespace Wye.App.ViewModels;

/// <summary>Branch atual, lista de branches, criação/checkout e as ações remotas (fetch, pull e push).</summary>
public sealed partial class BranchesViewModel(GitOperationRunner runner, Func<GitRepository?> repository) : ObservableObject
{
    private bool _suppressBranchCheckout;

    public ObservableCollection<Branch> Items { get; } = [];

    [ObservableProperty] private Branch? _selectedBranch;
    [ObservableProperty] private string _newBranchName = string.Empty;

    [ObservableProperty] private string _branchName = "—";
    [ObservableProperty] private int _ahead;
    [ObservableProperty] private int _behind;
    [ObservableProperty] private bool _hasUpstream;
    [ObservableProperty] private bool _hasRemote;

    public string CommitButtonText => $"Fazer commit em {BranchName}";
    public string PushText => HasUpstream ? $"Push ↑{Ahead}" : "Publicar branch";
    public string PullText => $"Pull ↓{Behind}";
    public string PushLabel => HasUpstream ? "Push" : "Publicar branch";

    public string PushDetail => (HasUpstream, Ahead) switch
    {
        (false, _) => "Não está no remoto",
        (true, 0) => "Nada para enviar",
        (true, 1) => "1 commit para enviar",
        (true, var n) => $"{n} commits para enviar",
    };

    public string PullDetail => Behind switch
    {
        0 => "Nada para receber",
        1 => "1 commit para receber",
        var n => $"{n} commits para receber",
    };

    public void ApplyStatus(BranchStatus branch)
    {
        BranchName = branch.Head ?? $"(HEAD destacado {branch.Oid?[..7]})";
        Ahead = branch.Ahead;
        Behind = branch.Behind;
        HasUpstream = branch.Upstream is not null;
        OnPropertyChanged(nameof(CommitButtonText));
        OnPropertyChanged(nameof(PushText));
        OnPropertyChanged(nameof(PullText));
        OnPropertyChanged(nameof(PushLabel));
        OnPropertyChanged(nameof(PushDetail));
        OnPropertyChanged(nameof(PullDetail));
    }

    public void ApplyBranches(IReadOnlyList<Branch> branches, string? currentHead)
    {
        _suppressBranchCheckout = true;
        try
        {
            Items.Clear();
            var localNames = branches.Where(b => !b.IsRemote).Select(b => b.Name).ToHashSet();
            foreach (var b in branches.Where(b => !b.IsRemote))
            {
                Items.Add(b);
            }

            // Remotas que ainda não têm branch local correspondente (como o Desktop faz na lista).
            foreach (var b in branches.Where(b => b.IsRemote && !localNames.Contains(b.LocalName)))
            {
                Items.Add(b);
            }

            SelectedBranch = Items.FirstOrDefault(b => !b.IsRemote && b.Name == currentHead);
        }
        finally
        {
            _suppressBranchCheckout = false;
        }
    }

    public void Clear() => Items.Clear();

    partial void OnSelectedBranchChanged(Branch? value)
    {
        var repo = repository();
        if (_suppressBranchCheckout || value is null || repo is null || value.IsCurrent)
        {
            return;
        }

        _ = runner.RunAsync($"Trocando para {value.Name}…", () => repo.CheckoutAsync(value));
    }

    [RelayCommand]
    private Task CreateBranchAsync()
    {
        var repo = repository();
        var name = NewBranchName.Trim();
        if (repo is null || name.Length == 0)
        {
            return Task.CompletedTask;
        }

        return runner.RunAsync($"Criando branch {name}…", async () =>
        {
            await repo.CreateBranchAsync(name);
            NewBranchName = string.Empty;
        });
    }

    [RelayCommand]
    private Task FetchAsync() =>
        repository() is not { } repo ? Task.CompletedTask : runner.RunAsync("Fetch…", p => repo.FetchAsync(null, p));

    [RelayCommand]
    private Task PullAsync() =>
        repository() is not { } repo ? Task.CompletedTask : runner.RunAsync("Pull…", p => repo.PullAsync(p));

    [RelayCommand]
    private Task PushAsync() =>
        repository() is not { } repo ? Task.CompletedTask : runner.RunAsync("Push…", p => repo.PushAsync(p));
}
