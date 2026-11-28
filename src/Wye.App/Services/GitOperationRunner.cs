using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Wye.Git;

namespace Wye.App.Services;

/// <summary>
/// Ponto único por onde toda operação git da UI passa: bloqueia reentrada (<see cref="IsBusy"/>),
/// mostra o progresso na barra de status, transforma falhas conhecidas em <see cref="ErrorText"/>
/// e, no final, chama o refresh recebido no construtor. Compartilhado por todos os painéis.
/// </summary>
public sealed partial class GitOperationRunner(Func<Task> refresh) : ObservableObject
{
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsIdle))]
    private bool _isBusy;

    [ObservableProperty] private string _statusText = "Pronto";

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasError))]
    private string? _errorText;

    public bool IsIdle => !IsBusy;
    public bool HasError => !string.IsNullOrEmpty(ErrorText);

    [RelayCommand]
    private void DismissError() => ErrorText = null;

    public Task RunAsync(string? status, Func<Task> action) => RunAsync(status, _ => action());

    /// <summary>Executa uma operação git mostrando progresso e erro, e atualiza a tela no final.</summary>
    public async Task RunAsync(string? status, Func<IProgress<string>, Task> action)
    {
        if (IsBusy)
        {
            return;
        }

        IsBusy = true;
        ErrorText = null;
        if (status is not null)
        {
            StatusText = status;
        }

        var progress = new Progress<string>(line => StatusText = line);
        try
        {
            await action(progress);
            if (status is not null)
            {
                StatusText = "Pronto";
            }
        }
        catch (Exception e) when (e is GitException or InvalidOperationException or IOException)
        {
            ErrorText = e.Message;
            StatusText = "Falhou";
        }
        finally
        {
            IsBusy = false;
            await refresh();
        }
    }
}
