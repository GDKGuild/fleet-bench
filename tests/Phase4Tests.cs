using System.Text;
using System.Text.Json;
using FleetBench.Api;
using Microsoft.Extensions.Configuration;
using Xunit;

namespace FleetBench.Tests;

public sealed class FileStoreTests
{
    [Theory]
    [InlineData("boot.ipxe")]
    [InlineData("firmware_2026.bin")]
    [InlineData("BIOS Update-1.2.img")]
    public void IsValidFileName_AcceptsPlainFileNames(string name)
    {
        Assert.True(FileStore.IsValidFileName(name));
    }

    [Theory]
    [InlineData("../secret.txt")]
    [InlineData("..\\secret.txt")]
    [InlineData("C:\\Windows\\system.ini")]
    [InlineData("/etc/passwd")]
    [InlineData("nested/file.bin")]
    [InlineData(".hidden")]
    [InlineData("trailing.")]
    [InlineData("a..b.bin")]
    [InlineData("")]
    public void IsValidFileName_RejectsPathsAndTraversal(string name)
    {
        Assert.False(FileStore.IsValidFileName(name));
    }

    [Fact]
    public void NormalizeKind_AcceptsOnlyKnownKinds()
    {
        Assert.Equal("pxe", FileStore.NormalizeKind("PXE"));
        Assert.Equal("bios", FileStore.NormalizeKind(" bios "));
        Assert.Null(FileStore.NormalizeKind("secrets"));
        Assert.Null(FileStore.NormalizeKind(null));
    }

    [Fact]
    public void ResolvePath_RejectsTraversalAndAbsoluteNames()
    {
        var store = CreateStore(out var root);

        Assert.Throws<ArgumentOutOfRangeException>(() => store.ResolvePath("bios", "../pxe/boot.ipxe"));
        Assert.Throws<ArgumentOutOfRangeException>(() => store.ResolvePath("bios", "..\\pxe\\boot.ipxe"));
        Assert.Throws<ArgumentOutOfRangeException>(() => store.ResolvePath("bios", Path.Combine(root, "outside.bin")));
        Assert.Throws<ArgumentOutOfRangeException>(() => store.ResolvePath("unknown", "boot.ipxe"));
    }

    [Fact]
    public void List_CreatesDirectoryAndReturnsTopLevelFiles()
    {
        var store = CreateStore(out var root);
        var directory = Path.Combine(root, "deploy", "bios");
        Directory.CreateDirectory(Path.Combine(directory, "nested"));
        File.WriteAllText(Path.Combine(directory, "firmware.bin"), "abc");
        File.WriteAllText(Path.Combine(directory, "nested", "ignored.bin"), "def");

        var files = store.List("bios");

        var entry = Assert.Single(files);
        Assert.Equal("firmware.bin", entry.Name);
        Assert.Equal(3, entry.SizeBytes);
        Assert.Equal("bios", entry.Kind);
        Assert.True(entry.ModifiedAt.UtcDateTime <= DateTime.UtcNow);
    }

    private static FileStore CreateStore(out string root)
    {
        root = Path.Combine(Path.GetTempPath(), "fleet-bench-files-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(Path.Combine(root, "deploy"));
        var configuration = new ConfigurationBuilder().AddInMemoryCollection([]).Build();
        return new FileStore(configuration, new TestEnvironment(root));
    }
}

public sealed class ShellProtocolTests
{
    [Fact]
    public void ParseAgentFrame_DecodesShellOutput()
    {
        var data = Convert.ToBase64String(Encoding.UTF8.GetBytes("prompt>"));
        var frame = ShellProtocol.ParseAgentFrame(Encoding.UTF8.GetBytes(
            $"{{\"type\":\"SHELL_OUTPUT\",\"sessionId\":\"s1\",\"data\":\"{data}\"}}"));

        Assert.NotNull(frame);
        Assert.Equal("SHELL_OUTPUT", frame.Type);
        Assert.Equal("s1", frame.SessionId);
        Assert.Equal("prompt>", Encoding.UTF8.GetString(frame.Data!));
    }

    [Theory]
    [InlineData("SHELL_READY")]
    [InlineData("SHELL_END")]
    public void ParseAgentFrame_RoutesLifecycleFrames(string type)
    {
        var frame = ShellProtocol.ParseAgentFrame(Encoding.UTF8.GetBytes(
            $"{{\"type\":\"{type}\",\"sessionId\":\"s2\"}}"));

        Assert.NotNull(frame);
        Assert.Equal(type, frame.Type);
        Assert.Equal("s2", frame.SessionId);
        Assert.Null(frame.Data);
    }

    [Fact]
    public void ParseAgentFrame_IgnoresNonShellFrames()
    {
        Assert.Null(ShellProtocol.ParseAgentFrame(Encoding.UTF8.GetBytes(
            "{\"type\":\"HEARTBEAT\",\"timestamp\":\"2026-01-01T00:00:00Z\"}")));
        Assert.Null(ShellProtocol.ParseAgentFrame(Encoding.UTF8.GetBytes("{\"type\":42}")));
    }

    [Theory]
    [InlineData("{\"type\":\"SHELL_END\"}")]
    [InlineData("{\"type\":\"SHELL_OUTPUT\",\"sessionId\":\"s1\"}")]
    [InlineData("{\"type\":\"SHELL_OUTPUT\",\"sessionId\":\"s1\",\"data\":\"not base64!\"}")]
    public void ParseAgentFrame_RejectsInvalidShellFrames(string json)
    {
        Assert.Throws<FormatException>(() => ShellProtocol.ParseAgentFrame(Encoding.UTF8.GetBytes(json)));
    }

    [Fact]
    public void ErrorFrame_ContainsOnlyErrorMessage()
    {
        var payload = ShellProtocol.ErrorFrame("Agent offline.");
        using var document = JsonDocument.Parse(payload);

        Assert.Equal("Agent offline.", document.RootElement.GetProperty("error").GetString());
        Assert.Single(document.RootElement.EnumerateObject());
    }
}
