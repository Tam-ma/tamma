using System.Text.RegularExpressions;
using FluentAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using NUnit.Framework;
using Tamma.Api.Services.PromptStore.Published;
using Tamma.Data;

namespace Tamma.Api.Tests.PromptStore.Published;

/// <summary>The kept prompts in Postgres.</summary>
[TestFixture]
public class KeptPromptsTests
{
    private IKeptPrompts _kept = null!;

    [SetUp]
    public async Task SetUp()
    {
        await ApiTestFixture.ResetDatabaseAsync();
        _kept = new PostgresKeptPrompts(ApiTestFixture.Factory.Services.GetRequiredService<IDbContextFactory<ControlPlaneDbContext>>());
    }

    private static KeptPromptSet Set(long seq) => new(seq, $"hash-{seq}", $"envelope-{seq}");
    private static Dictionary<string, byte[]> Texts(string sha256, params byte[] content) => new() { [sha256] = content };

    [Test]
    public async Task The_files_come_back_byte_for_byte_and_each_store_has_its_own_set()
    {
        (await _kept.FindSetAsync("production", default)).Should().BeNull();
        (await _kept.KeepAsync("production", Set(3), Texts("a", 1, 13, 10, 2), NoRoles, default)).Should().BeTrue();
        (await _kept.KeepAsync("staging", Set(9), Texts("b", 7), NoRoles, default)).Should().BeTrue();

        (await _kept.FindSetAsync("production", default)).Should().Be(Set(3));
        (await _kept.FindSetAsync("staging", default)).Should().Be(Set(9));
        (await _kept.FindTextsAsync(new[] { "a", "none" }, default)).Should().ContainSingle().Which.Value.Should().Equal(1, 13, 10, 2);
    }

    private static readonly Dictionary<string, string> NoRoles = new();

    [Test]
    public async Task A_system_prompt_is_found_only_by_its_store_role_and_hash_also_after_a_newer_set()
    {
        await _kept.KeepAsync("production", Set(1), new Dictionary<string, byte[]> { ["a"] = [1], ["task"] = [9] }, new Dictionary<string, string> { ["developer"] = "a" }, default);
        await _kept.KeepAsync("production", Set(2), Texts("b", 2), new Dictionary<string, string> { ["developer"] = "b" }, default);

        (await _kept.FindSystemPromptAsync("production", "developer", "a", default)).Should().Equal(1);
        (await _kept.FindSystemPromptAsync("production", "developer", "b", default)).Should().Equal(2);
        (await _kept.FindSystemPromptAsync("production", "tester", "a", default)).Should().BeNull();
        (await _kept.FindSystemPromptAsync("production", "developer", "task", default)).Should().BeNull();
        (await _kept.FindSystemPromptAsync("staging", "developer", "a", default)).Should().BeNull();
    }

    [Test]
    public async Task A_lower_number_never_replaces_a_higher_one()
    {
        await _kept.KeepAsync("production", Set(5), Texts("a", 1), NoRoles, default);
        (await _kept.KeepAsync("production", Set(4), Texts("b", 2), NoRoles, default)).Should().BeFalse();
        (await _kept.FindSetAsync("production", default)).Should().Be(Set(5));
        (await _kept.KeepAsync("production", Set(5), Texts("a", 3), NoRoles, default)).Should().BeTrue("a damaged file of the same set is written again");
        (await _kept.FindTextsAsync(new[] { "a" }, default))["a"].Should().Equal(3);
        (await _kept.KeepAsync("production", Set(6), Texts("a", 3), NoRoles, default)).Should().BeTrue();
        (await _kept.FindSetAsync("production", default)).Should().Be(Set(6));
    }

    [Test]
    public async Task Two_writers_cannot_both_keep_a_different_set_with_the_same_number()
    {
        var kept = await Task.WhenAll(Enumerable.Range(0, 8).Select(i =>
            Task.Run(() => _kept.KeepAsync("production", new KeptPromptSet(5, $"hash-{i}", $"envelope-{i}"), Texts("a", 1), NoRoles, default))));
        kept.Count(k => k).Should().Be(1);
        var winner = Array.IndexOf(kept, true);
        (await _kept.FindSetAsync("production", default)).Should().Be(new KeptPromptSet(5, $"hash-{winner}", $"envelope-{winner}"));
    }
}

[TestFixture]
public class KeptPromptsResidencyTests
{
    [Test]
    public void A_deploy_does_not_wipe_the_kept_prompts()
    {
        var folder = new DirectoryInfo(AppContext.BaseDirectory);
        while (folder is not null && !File.Exists(Path.Combine(folder.FullName, "src", "Tamma.Api", "Program.cs"))) folder = folder.Parent;
        var program = File.ReadAllText(Path.Combine(folder!.FullName, "src", "Tamma.Api", "Program.cs"));
        var wiped = Regex.Match(program, @"DROP TABLE IF EXISTS(?<tables>[\s\S]*?)CASCADE;");
        wiped.Success.Should().BeTrue();
        wiped.Groups["tables"].Value.Should().NotContain("kept_");
    }
}
