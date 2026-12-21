using FluentAssertions;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging;
using Moq;
using NUnit.Framework;
using Tamma.Activities.LlmCall.Tools;

namespace Tamma.Activities.Tests.LlmCall.Tools;

[TestFixture]
public class FileWriteToolTests
{
    private Mock<ILogger<FileWriteTool>> _loggerMock = null!;
    private string _workspaceRoot = null!;
    private FileWriteTool _tool = null!;

    [SetUp]
    public void SetUp()
    {
        _loggerMock = new Mock<ILogger<FileWriteTool>>();
        _workspaceRoot = Path.Combine(Path.GetTempPath(), $"tamma_test_{Guid.NewGuid():N}");
        Directory.CreateDirectory(_workspaceRoot);

        var config = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["ToolExecution:WorkspaceRoot"] = _workspaceRoot
            })
            .Build();

        _tool = new FileWriteTool(_loggerMock.Object, config);
    }

    [TearDown]
    public void TearDown()
    {
        if (Directory.Exists(_workspaceRoot))
            Directory.Delete(_workspaceRoot, recursive: true);
    }

    [Test]
    public async Task ExecuteAsync_NewFile_CreatesFile()
    {
        // Act
        var result = await _tool.ExecuteAsync("tc1",
            """{"path": "new_file.txt", "content": "Hello, World!"}""");

        // Assert
        result.Success.Should().BeTrue();
        result.Output.Should().Contain("Successfully wrote");
        result.Output.Should().Contain("13 characters");

        var writtenContent = await File.ReadAllTextAsync(
            Path.Combine(_workspaceRoot, "new_file.txt"));
        writtenContent.Should().Be("Hello, World!");
    }

    [Test]
    public async Task ExecuteAsync_ExistingFile_Overwrites()
    {
        // Arrange
        var filePath = Path.Combine(_workspaceRoot, "existing.txt");
        await File.WriteAllTextAsync(filePath, "old content");

        // Act
        var result = await _tool.ExecuteAsync("tc2",
            """{"path": "existing.txt", "content": "new content"}""");

        // Assert
        result.Success.Should().BeTrue();
        var writtenContent = await File.ReadAllTextAsync(filePath);
        writtenContent.Should().Be("new content");
    }

    [Test]
    public async Task ExecuteAsync_PathTraversal_ReturnsDenied()
    {
        // Act
        var result = await _tool.ExecuteAsync("tc3",
            """{"path": "../../../tmp/evil.txt", "content": "malicious"}""");

        // Assert
        result.Success.Should().BeFalse();
        result.Output.Should().Contain("Access denied");
    }

    [Test]
    public async Task ExecuteAsync_CreatesParentDirectories()
    {
        // Act
        var result = await _tool.ExecuteAsync("tc4",
            """{"path": "deep/nested/dir/file.txt", "content": "nested content"}""");

        // Assert
        result.Success.Should().BeTrue();

        var writtenContent = await File.ReadAllTextAsync(
            Path.Combine(_workspaceRoot, "deep", "nested", "dir", "file.txt"));
        writtenContent.Should().Be("nested content");
    }

    [Test]
    public async Task ExecuteAsync_MissingContentArgument_ReturnsError()
    {
        // Act
        var result = await _tool.ExecuteAsync("tc5", """{"path": "test.txt"}""");

        // Assert
        result.Success.Should().BeFalse();
        result.Output.Should().Contain("Error writing file");
    }

    // ── Port of tamma-desktop #1021: the tool never writes a secret file, links resolved first ──

    [TestCase(".env")]
    [TestCase("apps/api/.env")]
    [TestCase(".kube/config")]
    [TestCase("certs/server.key")]
    public async Task ExecuteAsync_ASecretFile_IsRefused_AndNothingIsWritten(string path)
    {
        var result = await _tool.ExecuteAsync("s1", Args(path));

        result.Success.Should().BeFalse();
        result.Output.Should().Contain("secret file");
        File.Exists(Path.Combine(_workspaceRoot, path)).Should().BeFalse();
    }

    [Test]
    public async Task ExecuteAsync_AnAbsoluteSecretPathInsideTheWorkspace_IsRefused()
    {
        var result = await _tool.ExecuteAsync("s2", Args(Path.Combine(_workspaceRoot, ".env")));

        result.Success.Should().BeFalse();
        result.Output.Should().Contain("secret file");
    }

    [Test]
    public async Task ExecuteAsync_ARelativeLinkToASecretFile_IsRefused()
    {
        await File.WriteAllTextAsync(Path.Combine(_workspaceRoot, ".env"), "X=made-up");
        File.CreateSymbolicLink(Path.Combine(_workspaceRoot, "settings.txt"), ".env");

        var result = await _tool.ExecuteAsync("s3", Args("settings.txt"));

        result.Success.Should().BeFalse();
        result.Output.Should().Contain("secret file");
        (await File.ReadAllTextAsync(Path.Combine(_workspaceRoot, ".env"))).Should().Be("X=made-up");
    }

    [Test]
    public async Task ExecuteAsync_ADanglingLinkToASecretFile_IsRefused()
    {
        File.CreateSymbolicLink(Path.Combine(_workspaceRoot, "settings.txt"), ".env");

        var result = await _tool.ExecuteAsync("s4", Args("settings.txt"));

        result.Success.Should().BeFalse();
        result.Output.Should().Contain("secret file");
        File.Exists(Path.Combine(_workspaceRoot, ".env")).Should().BeFalse();
    }

    [Test]
    public async Task ExecuteAsync_AParentFolderLinkIntoASecretFolder_IsRefused()
    {
        Directory.CreateDirectory(Path.Combine(_workspaceRoot, ".kube"));
        Directory.CreateSymbolicLink(Path.Combine(_workspaceRoot, "cluster"), ".kube");

        var result = await _tool.ExecuteAsync("s5", Args("cluster/config"));

        result.Success.Should().BeFalse();
        result.Output.Should().Contain("secret file");
        File.Exists(Path.Combine(_workspaceRoot, ".kube", "config")).Should().BeFalse();
    }

    [Test]
    public async Task ExecuteAsync_ALinkToAnOrdinaryFile_StillWrites()
    {
        File.CreateSymbolicLink(Path.Combine(_workspaceRoot, "alias.txt"), "real.txt");

        var result = await _tool.ExecuteAsync("s6", Args("alias.txt"));

        result.Success.Should().BeTrue();
        (await File.ReadAllTextAsync(Path.Combine(_workspaceRoot, "real.txt"))).Should().Be("X=made-up");
    }

    [Test]
    public async Task ExecuteAsync_APathOutsideTheWorkspace_IsRefused()
    {
        var result = await _tool.ExecuteAsync("s7", Args("../../.ssh/authorized_keys"));

        result.Success.Should().BeFalse();
    }

    [Test]
    public async Task ExecuteAsync_ATrailingSeparatorOnAFile_StillFails()
    {
        await File.WriteAllTextAsync(Path.Combine(_workspaceRoot, "report.txt"), "kept");

        var result = await _tool.ExecuteAsync("s8", Args("report.txt/"));

        result.Success.Should().BeFalse();
        (await File.ReadAllTextAsync(Path.Combine(_workspaceRoot, "report.txt"))).Should().Be("kept");
    }

    [Test]
    public async Task ExecuteAsync_AWorkspaceUnderASecretLookingFolder_StillWritesOrdinaryFiles()
    {
        var root = Path.Combine(_workspaceRoot, ".azure", "repo");
        Directory.CreateDirectory(root);
        var tool = new FileWriteTool(_loggerMock.Object, new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?> { ["ToolExecution:WorkspaceRoot"] = root }).Build());

        var relative = await tool.ExecuteAsync("s9", Args("src/app.ts"));
        var absolute = await tool.ExecuteAsync("s10", Args(Path.Combine(root, "src", "b.ts")));
        var secret = await tool.ExecuteAsync("s11", Args(".env"));

        relative.Success.Should().BeTrue(relative.Output);
        absolute.Success.Should().BeTrue(absolute.Output);
        secret.Success.Should().BeFalse();
    }

    private static string Args(string path) =>
        System.Text.Json.JsonSerializer.Serialize(new { path, content = "X=made-up" });

    [Test]
    public void ToolName_IsFileWrite()
    {
        _tool.ToolName.Should().Be("file_write");
    }
}
