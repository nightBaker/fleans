using System.Security.Cryptography;
using System.Text;
using System.Xml;
using System.Xml.Linq;

namespace Fleans.Cli;

/// <summary>
/// A .bpmn file of the repository: the process it deploys and a SHA-256 of its text, the same
/// hash <c>GET /Definitions/latest</c> returns as <c>bpmnSha256</c> (UTF-8, no byte-order mark).
/// </summary>
internal sealed record BpmnFile(string DisplayPath, string ProcessKey, string Xml, string Sha256)
{
    private static readonly XNamespace Bpmn = "http://www.omg.org/spec/BPMN/20100524/MODEL";

    /// <exception cref="BpmnFileException">The file is not a BPMN document Fleans can deploy unambiguously.</exception>
    public static BpmnFile Load(string fullPath, string displayPath)
    {
        // ReadAllText drops a UTF-8 byte-order mark, which the API never stores either.
        var xml = File.ReadAllText(fullPath);
        return new BpmnFile(displayPath, ReadProcessKey(xml, displayPath), xml, Hash(xml));
    }

    public static string Hash(string xml) =>
        Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(xml)));

    // Mirrors the engine's choice of process (BpmnConverter.SelectProcess): the one marked
    // isExecutable="true", else the first with a start event, else the first. Two executable
    // processes in one file would deploy only one of them, so the file is rejected instead.
    private static string ReadProcessKey(string xml, string displayPath)
    {
        XDocument doc;
        try
        {
            using var reader = XmlReader.Create(new StringReader(xml), new XmlReaderSettings
            {
                DtdProcessing = DtdProcessing.Prohibit,
                XmlResolver = null,
            });
            doc = XDocument.Load(reader);
        }
        catch (XmlException ex)
        {
            throw new BpmnFileException(displayPath, $"not valid XML: {ex.Message}");
        }

        var processes = doc.Descendants(Bpmn + "process").ToList();
        if (processes.Count == 0)
            throw new BpmnFileException(displayPath, "no BPMN <process> element");

        var executable = processes
            .Where(p => string.Equals((string?)p.Attribute("isExecutable"), "true", StringComparison.OrdinalIgnoreCase))
            .ToList();
        if (executable.Count > 1)
            throw new BpmnFileException(displayPath,
                $"{executable.Count} executable processes ({string.Join(", ", executable.Select(p => (string?)p.Attribute("id")))}); " +
                "Fleans deploys one process per file, so keep one executable process in each file");

        var process = executable.FirstOrDefault()
            ?? processes.FirstOrDefault(p => p.Elements(Bpmn + "startEvent").Any())
            ?? processes[0];
        var key = (string?)process.Attribute("id");
        if (string.IsNullOrWhiteSpace(key))
            throw new BpmnFileException(displayPath, "the process has no id attribute");
        return key;
    }
}

internal sealed class BpmnFileException(string displayPath, string reason)
    : Exception($"{displayPath}: {reason}")
{
    public string DisplayPath { get; } = displayPath;
}
