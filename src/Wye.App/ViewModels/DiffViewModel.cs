using System.Collections.ObjectModel;
using CommunityToolkit.Mvvm.ComponentModel;
using Wye.Core.Models;

namespace Wye.App.ViewModels;

/// <summary>
/// Painel de diff único, compartilhado por Mudanças e Histórico. A geração evita que um diff
/// pedido antes (e que chegou depois) sobrescreva o mais recente.
/// </summary>
public sealed partial class DiffViewModel : ObservableObject
{
    private int _generation;

    public ObservableCollection<DiffLineViewModel> Lines { get; } = [];

    [ObservableProperty] private string? _message;
    [ObservableProperty] private string? _title;

    /// <summary>Diff exibido agora (base para o stage de linhas).</summary>
    public FileDiff Current { get; private set; } = FileDiff.Empty;

    /// <summary>Começa um carregamento; o resultado só vale se <see cref="IsCurrent"/> ainda for verdadeiro.</summary>
    public int BeginLoad() => ++_generation;

    public bool IsCurrent(int generation) => generation == _generation;

    public void Show(string title, FileDiff diff)
    {
        Current = diff;
        Title = title;
        Lines.Clear();
        Message = diff switch
        {
            { IsTooLarge: true } => "Diff grande demais para exibir (> 70 MB).",
            { IsBinary: true } => "Arquivo binário.",
            { Hunks.Count: 0 } => "Sem mudanças deste lado. Alterne entre \"Não preparadas\" e \"Preparadas\".",
            _ => null,
        };

        foreach (var line in diff.Lines)
        {
            Lines.Add(new DiffLineViewModel(line));
        }

        OnPropertyChanged(nameof(Current));
    }

    public void Clear()
    {
        _generation++;
        Current = FileDiff.Empty;
        Lines.Clear();
        Title = null;
        Message = null;
        OnPropertyChanged(nameof(Current));
    }
}
