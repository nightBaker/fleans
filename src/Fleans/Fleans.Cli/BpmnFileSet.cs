namespace Fleans.Cli;

/// <summary>The .bpmn files named on the command line, loaded and checked as one set.</summary>
internal static class BpmnFileSet
{
    /// <summary>
    /// Loads every file in <paramref name="paths"/>; a directory means each <c>*.bpmn</c> under it.
    /// Returns the files, and an error for each one that cannot be deployed or that deploys the
    /// same process as another file (two files would overwrite each other's versions).
    /// </summary>
    public static (List<BpmnFile> Files, List<string> Errors) Load(IReadOnlyList<string> paths, string workingDirectory)
    {
        var files = new List<BpmnFile>();
        var errors = new List<string>();

        foreach (var fullPath in Expand(paths, workingDirectory, errors))
        {
            var display = Path.GetRelativePath(workingDirectory, fullPath).Replace('\\', '/');
            try
            {
                files.Add(BpmnFile.Load(fullPath, display));
            }
            catch (BpmnFileException ex)
            {
                errors.Add(ex.Message);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                errors.Add($"{display}: {ex.Message}");
            }
        }

        foreach (var duplicate in files.GroupBy(f => f.ProcessKey, StringComparer.Ordinal).Where(g => g.Count() > 1))
            errors.Add($"process '{duplicate.Key}' is in more than one file: {string.Join(", ", duplicate.Select(f => f.DisplayPath))}");

        return (files, errors);
    }

    // An unreadable directory is skipped rather than ending the run.
    private static readonly EnumerationOptions Search = new() { RecurseSubdirectories = true, IgnoreInaccessible = true };

    // Build output and tool folders hold copies of a repository's files, which would count as
    // a second file for the same process. A file named on the command line is always read.
    private static readonly HashSet<string> SkippedDirectories = new(StringComparer.OrdinalIgnoreCase) { "bin", "obj", "node_modules" };

    private static bool InSkippedDirectory(string root, string file)
    {
        var directories = Path.GetRelativePath(root, file).Split(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar)[..^1];
        return directories.Any(d => d.StartsWith('.') || SkippedDirectories.Contains(d));
    }

    private static IEnumerable<string> Expand(IReadOnlyList<string> paths, string workingDirectory, List<string> errors)
    {
        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (var path in paths.Count == 0 ? new[] { "." } : paths)
        {
            var full = Path.GetFullPath(path, workingDirectory);
            IEnumerable<string> found;
            if (Directory.Exists(full))
                found = Directory.EnumerateFiles(full, "*.bpmn", Search)
                    .Where(f => !InSkippedDirectory(full, f))
                    .Order(StringComparer.Ordinal);
            else if (File.Exists(full))
                found = [full];
            else
            {
                errors.Add($"{path}: no such file or directory");
                continue;
            }

            foreach (var file in found)
                if (seen.Add(file))
                    yield return file;
        }
    }
}
