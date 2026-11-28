using Wye.App.Services;
using Wye.Git;

namespace Wye.App.Tests;

/// <summary>Contrato do RunAsync: reentrada, limpeza do erro, falhas conhecidas e refresh no final.</summary>
public sealed class GitOperationRunnerTests
{
    private int _refreshes;

    private GitOperationRunner NewRunner() => new(() =>
    {
        _refreshes++;
        return Task.CompletedTask;
    });

    [Fact]
    public async Task Success_sets_status_and_refreshes()
    {
        var runner = NewRunner();
        var sawBusy = false;

        await runner.RunAsync("Trabalhando…", () =>
        {
            sawBusy = runner.IsBusy && !runner.IsIdle && runner.StatusText == "Trabalhando…";
            return Task.CompletedTask;
        });

        Assert.True(sawBusy);
        Assert.False(runner.IsBusy);
        Assert.Equal("Pronto", runner.StatusText);
        Assert.Null(runner.ErrorText);
        Assert.Equal(1, _refreshes);
    }

    [Fact]
    public async Task Null_status_keeps_current_status_text()
    {
        var runner = NewRunner();
        runner.StatusText = "Antes";

        await runner.RunAsync(null, () => Task.CompletedTask);

        Assert.Equal("Antes", runner.StatusText);
        Assert.Equal(1, _refreshes);
    }

    [Fact]
    public async Task Blocks_reentrance_while_busy()
    {
        var runner = NewRunner();
        var gate = new TaskCompletionSource();
        var innerRan = false;

        var first = runner.RunAsync("Primeira", () => gate.Task);
        await runner.RunAsync("Segunda", () =>
        {
            innerRan = true;
            return Task.CompletedTask;
        });

        Assert.False(innerRan);
        Assert.Equal(0, _refreshes); // a chamada barrada não faz refresh
        gate.SetResult();
        await first;
        Assert.Equal(1, _refreshes);
    }

    [Fact]
    public async Task Clears_previous_error_when_starting()
    {
        var runner = NewRunner();
        runner.ErrorText = "erro antigo";
        string? errorDuringRun = "não rodou";

        await runner.RunAsync(null, () =>
        {
            errorDuringRun = runner.ErrorText;
            return Task.CompletedTask;
        });

        Assert.Null(errorDuringRun);
        Assert.False(runner.HasError);
    }

    public static TheoryData<Exception> KnownFailures() =>
    [
        new GitException("git falhou", ["status"], new GitResult(128, "", "fatal")),
        new InvalidOperationException("estado inválido"),
        new IOException("disco"),
    ];

    [Theory]
    [MemberData(nameof(KnownFailures))]
    public async Task Known_failures_become_error_text_and_still_refresh(Exception failure)
    {
        var runner = NewRunner();

        await runner.RunAsync("Operação…", () => throw failure);

        Assert.Equal(failure.Message, runner.ErrorText);
        Assert.True(runner.HasError);
        Assert.Equal("Falhou", runner.StatusText);
        Assert.False(runner.IsBusy);
        Assert.Equal(1, _refreshes);
    }

    [Fact]
    public async Task Unknown_failure_propagates_but_refreshes_in_finally()
    {
        var runner = NewRunner();

        await Assert.ThrowsAsync<ArgumentException>(() => runner.RunAsync(null, () => throw new ArgumentException("x")));

        Assert.False(runner.IsBusy);
        Assert.Equal(1, _refreshes);
    }

    [Fact]
    public void Dismiss_error_clears_it()
    {
        var runner = NewRunner();
        runner.ErrorText = "erro";

        runner.DismissErrorCommand.Execute(null);

        Assert.Null(runner.ErrorText);
    }
}
