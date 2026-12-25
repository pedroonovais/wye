namespace Wye.Git;

/// <summary>
/// Localiza o executável do GitHub CLI (`gh`) instalado no sistema.
/// Assim como <see cref="GitLocator"/>, respeita uma variável de ambiente (`WYE_GH`)
/// para permitir substituição pelo usuário ou scripts fake em testes.
/// </summary>
public static class GhLocator
{
    public static string? FindGh()
    {
        var overridePath = Environment.GetEnvironmentVariable("WYE_GH");
        if (!string.IsNullOrEmpty(overridePath) && File.Exists(overridePath))
        {
            return overridePath;
        }

        var exe = OperatingSystem.IsWindows() ? "gh.exe" : "gh";
        var candidates = (Environment.GetEnvironmentVariable("PATH") ?? string.Empty)
            .Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries)
            .Select(dir => Path.Combine(dir.Trim('"'), exe))
            .ToList();

        if (OperatingSystem.IsWindows())
        {
            foreach (var root in new[]
                     {
                         Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles),
                         Environment.GetFolderPath(Environment.SpecialFolder.ProgramFilesX86),
                         Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Programs"),
                     })
            {
                if (!string.IsNullOrEmpty(root))
                {
                    candidates.Add(Path.Combine(root, "GitHub CLI", "gh.exe"));
                }
            }
        }
        else if (OperatingSystem.IsMacOS())
        {
            candidates.AddRange(["/opt/homebrew/bin/gh", "/usr/local/bin/gh"]);
        }

        return candidates.FirstOrDefault(File.Exists);
    }
}
