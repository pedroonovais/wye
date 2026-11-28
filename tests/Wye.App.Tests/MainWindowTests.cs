using Avalonia;
using Avalonia.Headless;
using Avalonia.Headless.XUnit;
using Avalonia.Styling;
using Avalonia.Threading;
using Wye.App.ViewModels;
using Wye.App.Views;
using Wye.Data;
using Wye.Git;

[assembly: AvaloniaTestApplication(typeof(Wye.App.Tests.TestAppBuilder))]

namespace Wye.App.Tests;

public static class TestAppBuilder
{
    public static AppBuilder BuildAvaloniaApp() =>
        AppBuilder.Configure<App>()
            .UseSkia()
            .WithInterFont()
            .UseHeadless(new AvaloniaHeadlessPlatformOptions { UseHeadlessDrawing = false });
}

/// <summary>
/// Teste de interface sem tela: abre a janela real sobre um repositório temporário,
/// faz stage parcial e commit pelos comandos da UI e salva capturas em PNG.
/// Defina WYE_SCREENSHOTS=&lt;pasta&gt; para escolher onde salvar.
/// </summary>
public sealed class MainWindowTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "wye-ui", Guid.NewGuid().ToString("N"));

    private static string ShotsDir =>
        Environment.GetEnvironmentVariable("WYE_SCREENSHOTS") is { Length: > 0 } d
            ? d
            : Path.Combine(AppContext.BaseDirectory, "screenshots");

    public void Dispose()
    {
        try
        {
            Directory.Delete(_root, true);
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

    [AvaloniaFact]
    public async Task Stage_lines_and_commit_through_the_ui()
    {
        // Repositório de exemplo com um commit e mudanças em dois lugares do mesmo arquivo.
        var git = await GitLocator.CreateRunnerAsync();
        var repoPath = Path.Combine(_root, "demo");
        var repo = await GitRepository.InitAsync(git, repoPath);
        foreach (var (k, v) in new[] { ("user.name", "Demo"), ("user.email", "demo@example.com"), ("commit.gpgsign", "false") })
        {
            await git.RunAsync(repoPath, ["config", k, v]);
        }

        var file = Path.Combine(repoPath, "Program.cs");
        await File.WriteAllTextAsync(file,
            "using System;\n\nclass Program\n{\n    static void Main()\n    {\n        Console.WriteLine(\"Olá\");\n    }\n}\n");
        await repo.StageFilesAsync(["Program.cs"]);
        await repo.CommitAsync("Commit inicial");
        await File.WriteAllTextAsync(file,
            "using System;\nusing System.Linq;\n\nclass Program\n{\n    static void Main()\n    {\n        Console.WriteLine(\"Olá, wye!\");\n    }\n}\n");
        await File.WriteAllTextAsync(Path.Combine(repoPath, "README.md"), "# Demo\n");

        var store = new RepositoryStore(Path.Combine(_root, "wye.db"));
        store.Add(repoPath);
        store.SetSetting("last-repository", Path.GetFullPath(repoPath));

        var vm = new MainWindowViewModel(store);
        var window = new MainWindow { DataContext = vm, Width = 1280, Height = 800 };
        window.Show();

        await vm.InitializeAsync();
        await WaitUntil(() => vm.Changes.Files.Count == 2, "status com 2 arquivos");

        vm.Changes.SelectedFile = vm.Changes.Files.Single(f => f.Path == "Program.cs");
        await WaitUntil(() => vm.Diff.Lines.Count > 0, "diff do Program.cs");

        // Seleciona só a linha adicionada "using System.Linq;" e prepara.
        vm.Diff.Lines.Single(l => l.IsAdd && l.Text == "using System.Linq;").IsSelected = true;
        Save(window, "1-changes.png");

        await vm.Changes.StageSelectedLinesCommand.ExecuteAsync(null);
        await WaitUntil(() => vm.Changes.Files.Single(f => f.Path == "Program.cs").StageState is null, "arquivo parcialmente preparado");

        var index = (await git.RunAsync(repoPath, ["show", ":Program.cs"])).Stdout;
        Assert.Contains("using System.Linq;", index);
        Assert.Contains("Console.WriteLine(\"Olá\");", index); // a outra mudança não foi junto

        vm.Changes.CommitSummary = "Adiciona using System.Linq";
        Assert.True(vm.Changes.CommitCommand.CanExecute(null));
        await vm.Changes.CommitCommand.ExecuteAsync(null);
        await WaitUntil(() => vm.Runner.StatusText.StartsWith("Commit", StringComparison.Ordinal), "commit concluído");

        var log = await repo.GetCommitsAsync();
        Assert.Equal("Adiciona using System.Linq", log[0].Summary);
        Assert.Equal(2, vm.Changes.Files.Count); // Program.cs (resto) + README.md continuam pendentes

        vm.SelectedTabIndex = 1;
        await WaitUntil(() => vm.History.Commits.Count == 2 && vm.Diff.Lines.Count > 0, "histórico com diff");
        vm.History.SelectedCommit = vm.History.Commits[0];
        await WaitUntil(() => vm.Diff.Lines.Count > 0, "diff do último commit");
        Save(window, "2-history.png");

        vm.SelectedTabIndex = 0;
        vm.Changes.SelectedFile = vm.Changes.Files.Single(f => f.Path == "Program.cs");
        await WaitUntil(() => vm.Diff.Lines.Count > 0, "diff do Program.cs de novo");
        vm.Diff.Lines.First(l => l.IsDelete).IsSelected = true;
        Application.Current!.RequestedThemeVariant = ThemeVariant.Dark;
        Save(window, "3-changes-dark.png");
        Application.Current.RequestedThemeVariant = ThemeVariant.Default;

        window.Close();
        vm.Dispose();
    }

    /// <summary>
    /// Paridade dos painéis depois da divisão do ViewModel: alternar preparado/não preparado,
    /// criar e trocar de branch, publicar/fetch/pull e a atualização automática pelo watcher.
    /// </summary>
    [AvaloniaFact]
    public async Task Branches_remotes_and_watcher_through_the_panels()
    {
        var git = await GitLocator.CreateRunnerAsync();
        var repoPath = Path.Combine(_root, "demo");
        var repo = await GitRepository.InitAsync(git, repoPath);
        foreach (var (k, v) in new[] { ("user.name", "Demo"), ("user.email", "demo@example.com"), ("commit.gpgsign", "false") })
        {
            await git.RunAsync(repoPath, ["config", k, v]);
        }

        await File.WriteAllTextAsync(Path.Combine(repoPath, "a.txt"), "um\n");
        await repo.StageFilesAsync(["a.txt"]);
        await repo.CommitAsync("Inicial");
        var bare = Path.Combine(_root, "remote.git");
        await git.RunAsync(_root, ["init", "--bare", "-b", "main", bare]);
        await repo.AddRemoteAsync("origin", bare);

        var store = new RepositoryStore(Path.Combine(_root, "wye.db"));
        store.Add(repoPath);
        var vm = new MainWindowViewModel(store);
        var window = new MainWindow { DataContext = vm, Width = 1280, Height = 800 };
        window.Show();
        await vm.InitializeAsync();
        await WaitUntil(() => vm.Branches.BranchName == "main" && vm.Branches.HasRemote, "branch main com remoto");
        Assert.True(vm.Changes.IsClean);
        Assert.Equal("Publicar branch", vm.Branches.PushLabel);

        // Publica (push --set-upstream), depois fetch e pull sem novidades.
        await vm.Branches.PushCommand.ExecuteAsync(null);
        await WaitUntil(() => vm.Branches.HasUpstream, "branch publicada");
        Assert.Null(vm.Runner.ErrorText);
        Assert.Equal("Nada para enviar", vm.Branches.PushDetail);
        await vm.Branches.FetchCommand.ExecuteAsync(null);
        await vm.Branches.PullCommand.ExecuteAsync(null);
        Assert.Null(vm.Runner.ErrorText);
        Assert.Equal("Nada para receber", vm.Branches.PullDetail);

        // Watcher: editar o arquivo fora do app atualiza a lista sozinho.
        await File.WriteAllTextAsync(Path.Combine(repoPath, "a.txt"), "um\ndois\n");
        await WaitUntil(() => vm.Changes.Files.Count == 1, "watcher detectou a mudança");
        Assert.False(vm.Changes.IsClean);

        vm.Changes.SelectedFile = vm.Changes.Files[0];
        await WaitUntil(() => vm.Diff.Lines.Count > 0 && vm.Changes.CanStageLines, "diff não preparado");
        vm.Changes.ShowStaged = true;
        await WaitUntil(() => vm.Diff.Message is not null && !vm.Changes.CanUnstageLines, "lado preparado vazio");
        Assert.EndsWith("(preparado)", vm.Diff.Title, StringComparison.Ordinal);
        vm.Changes.ShowStaged = false;
        await WaitUntil(() => vm.Diff.Title?.EndsWith("(não preparado)", StringComparison.Ordinal) == true, "volta ao não preparado");

        // Cria uma branch (vira a atual) e volta para main pela lista.
        vm.Branches.NewBranchName = "topico";
        await vm.Branches.CreateBranchCommand.ExecuteAsync(null);
        await WaitUntil(() => vm.Branches.BranchName == "topico", "branch criada e atual");
        Assert.Equal(string.Empty, vm.Branches.NewBranchName);
        Assert.Equal("Fazer commit em topico", vm.Branches.CommitButtonText);

        vm.Branches.SelectedBranch = vm.Branches.Items.Single(b => b.Name == "main");
        await WaitUntil(() => vm.Branches.BranchName == "main" && vm.Runner.IsIdle, "de volta à main");
        Assert.Null(vm.Runner.ErrorText);
        Save(window, "4-branches.png");

        window.Close();
        vm.Dispose();
    }

    [AvaloniaFact]
    public async Task Shows_welcome_screen_without_repositories()
    {
        var store = new RepositoryStore(Path.Combine(_root, "wye.db"));
        var vm = new MainWindowViewModel(store);
        var window = new MainWindow { DataContext = vm, Width = 1280, Height = 800 };
        window.Show();

        await vm.InitializeAsync();
        Dispatcher.UIThread.RunJobs();

        Assert.False(vm.HasRepository);
        Assert.True(vm.HasNoRepository);
        Assert.Equal("wye", vm.WindowTitle);
        Save(window, "0-welcome.png");

        Application.Current!.RequestedThemeVariant = ThemeVariant.Dark;
        Save(window, "0-welcome-dark.png");
        Application.Current.RequestedThemeVariant = ThemeVariant.Default;

        window.Close();
        vm.Dispose();
    }
}
