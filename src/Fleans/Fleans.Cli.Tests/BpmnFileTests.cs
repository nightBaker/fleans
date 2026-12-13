namespace Fleans.Cli.Tests;

[TestClass]
public class BpmnFileTests
{
    [TestMethod]
    public void Load_TakesTheExecutableProcessAsTheKey()
    {
        using var dir = new TestBpmn.TempDir();
        var xml = """
            <definitions xmlns="http://www.omg.org/spec/BPMN/20100524/MODEL">
              <process id="pool-a" isExecutable="false"><startEvent id="s" /></process>
              <process id="order-process" isExecutable="true" />
            </definitions>
            """;
        var path = dir.Write("order.bpmn", xml);

        var file = BpmnFile.Load(path, "order.bpmn");

        Assert.AreEqual("order-process", file.ProcessKey);
        Assert.AreEqual(xml, file.Xml);
    }

    [TestMethod]
    public void Load_WithoutAnExecutableFlag_TakesTheProcessWithAStartEvent()
    {
        using var dir = new TestBpmn.TempDir();
        var path = dir.Write("p.bpmn", """
            <definitions xmlns="http://www.omg.org/spec/BPMN/20100524/MODEL">
              <process id="no-start" />
              <process id="with-start"><startEvent id="s" /></process>
            </definitions>
            """);

        Assert.AreEqual("with-start", BpmnFile.Load(path, "p.bpmn").ProcessKey);
    }

    [TestMethod]
    public void Load_HashesTheTextWithoutTheByteOrderMark_AsTheServerDoes()
    {
        using var dir = new TestBpmn.TempDir();
        var xml = TestBpmn.Process("order-process");
        var withBom = BpmnFile.Load(dir.Write("a.bpmn", xml, withBom: true), "a.bpmn");
        var without = BpmnFile.Load(dir.Write("b.bpmn", xml), "b.bpmn");

        Assert.AreEqual(xml, withBom.Xml);
        Assert.AreEqual(without.Sha256, withBom.Sha256);
        Assert.AreEqual(BpmnFile.Hash(xml), withBom.Sha256);
        Assert.AreEqual(64, withBom.Sha256.Length);
    }

    [TestMethod]
    public void Load_TwoExecutableProcesses_IsRejected()
    {
        using var dir = new TestBpmn.TempDir();
        var path = dir.Write("two.bpmn", """
            <definitions xmlns="http://www.omg.org/spec/BPMN/20100524/MODEL">
              <process id="a" isExecutable="true" />
              <process id="b" isExecutable="true" />
            </definitions>
            """);

        var ex = Assert.ThrowsExactly<BpmnFileException>(() => BpmnFile.Load(path, "two.bpmn"));
        StringAssert.Contains(ex.Message, "2 executable processes (a, b)");
    }

    [TestMethod]
    [DataRow("<definitions xmlns=\"http://www.omg.org/spec/BPMN/20100524/MODEL\" />", "no BPMN <process> element")]
    [DataRow("<definitions><process id=\"x\"></definitions>", "not valid XML")]
    [DataRow("<!DOCTYPE d [<!ENTITY e \"x\">]><definitions />", "not valid XML")]
    [DataRow("<definitions xmlns=\"http://www.omg.org/spec/BPMN/20100524/MODEL\"><process /></definitions>", "no id attribute")]
    public void Load_AFileFleansCannotDeploy_IsRejected(string xml, string reason)
    {
        using var dir = new TestBpmn.TempDir();
        var path = dir.Write("bad.bpmn", xml);

        var ex = Assert.ThrowsExactly<BpmnFileException>(() => BpmnFile.Load(path, "bad.bpmn"));
        StringAssert.StartsWith(ex.Message, "bad.bpmn: ");
        StringAssert.Contains(ex.Message, reason);
    }

    [TestMethod]
    public void LoadSet_SearchesDirectories_AndRejectsTwoFilesForOneProcess()
    {
        using var dir = new TestBpmn.TempDir();
        dir.Write("processes/a.bpmn", TestBpmn.Process("order-process"));
        dir.Write("processes/nested/b.bpmn", TestBpmn.Process("invoice"));
        dir.Write("processes/readme.txt", "not bpmn");
        dir.Write("old/a-copy.bpmn", TestBpmn.Process("order-process"));

        var (files, errors) = BpmnFileSet.Load(["processes"], dir.Path);
        Assert.AreEqual(0, errors.Count, string.Join("; ", errors));
        CollectionAssert.AreEqual(new[] { "processes/a.bpmn", "processes/nested/b.bpmn" },
            files.Select(f => f.DisplayPath).ToArray());

        (_, errors) = BpmnFileSet.Load([".", "missing.bpmn"], dir.Path);
        CollectionAssert.Contains(errors, "missing.bpmn: no such file or directory");
        Assert.IsTrue(errors.Any(e => e.StartsWith("process 'order-process' is in more than one file: ", StringComparison.Ordinal)),
            string.Join("; ", errors));
    }
}
