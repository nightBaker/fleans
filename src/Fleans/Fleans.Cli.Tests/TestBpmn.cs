namespace Fleans.Cli.Tests;

internal static class TestBpmn
{
    public static string Process(string id, bool executable = true) => $"""
        <?xml version="1.0" encoding="UTF-8"?>
        <definitions xmlns="http://www.omg.org/spec/BPMN/20100524/MODEL" id="defs-{id}">
          <process id="{id}" isExecutable="{(executable ? "true" : "false")}">
            <startEvent id="start" />
            <endEvent id="end" />
            <sequenceFlow id="f1" sourceRef="start" targetRef="end" />
          </process>
        </definitions>
        """;

    /// <summary>A fresh temporary directory, deleted by <see cref="IDisposable.Dispose"/>.</summary>
    public sealed class TempDir : IDisposable
    {
        public string Path { get; } = Directory.CreateTempSubdirectory("fleans-cli-tests-").FullName;

        public string Write(string relativePath, string content, bool withBom = false)
        {
            var full = System.IO.Path.Combine(Path, relativePath);
            Directory.CreateDirectory(System.IO.Path.GetDirectoryName(full)!);
            File.WriteAllText(full, content, new System.Text.UTF8Encoding(withBom));
            return full;
        }

        public void Dispose() => Directory.Delete(Path, recursive: true);
    }
}
