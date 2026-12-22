using System.Text;
using System.Text.Json.Nodes;
using FluentAssertions;
using Microsoft.Extensions.Logging;
using NUnit.Framework;
using Tamma.Api.Services.PromptStore.Published;
using Tamma.FlowStore;
using static Tamma.Api.Tests.PromptStore.Published.SignedPromptStore;

namespace Tamma.Api.Tests.PromptStore.Published;

/// <summary>The API's prompts from the signed flow store, and their kept copy.</summary>
[TestFixture]
public class PublishedPromptReaderTests
{
    private const string Role = "tester/_system";
    private const string Look = "tester/look";

    private SignedPromptStore _store = null!;
    private InMemoryKeptPrompts _kept = null!;
    private PublishedPromptState _state = null!;
    private Logs _logs = null!;

    [SetUp]
    public void SetUp()
    {
        _store = new SignedPromptStore();
        _kept = new InMemoryKeptPrompts();
        _logs = new Logs();
        _state = new PublishedPromptState();
    }

    private PublishedPromptReader Reader(PublishedPromptState? state = null, BrainFlowStoreOptions? options = null)
        => new(options ?? _store.Options, state ?? _state, _kept, _logs, options is { Missing.Count: > 0 } ? null : _store);

    private static Dictionary<string, string> Files(string look = "Secret look", string role = "Secret role")
        => new() { [Role] = File(role), [Look] = File(look) };

    private string? Body(string name) => _state.Active?.Find(name)?.Body;

    [Test]
    public async Task A_prompt_is_the_whole_file_without_its_front_matter()
    {
        const string body = "\nSecret {{item}}\n\n## Standalone input and reply\n\nReply with: x\n";
        var files = Files();
        files[Look] = File(body, 7, "variables: item, more\nenableTools: true\nmaxTokens: 1234\n");
        _store.Publish(3, files);

        await Reader().RefreshAsync(default);

        var prompt = _state.Active!.Find(Look)!;
        prompt.Body.Should().Be(body);
        prompt.Version.Should().Be(7);
        prompt.Variables.Should().Equal("item", "more");
        prompt.EnableTools.Should().BeTrue();
        prompt.MaxTokens.Should().Be(1234);
        prompt.Sha256.Should().Be(StoreText.Sha256Of(Encoding.UTF8.GetBytes(files[Look])));
        _state.Active.Seq.Should().Be(3);
        _state.Active.Unavailable.Should().BeEmpty();
    }

    [Test]
    public async Task Front_matter_a_file_leaves_out_has_defaults()
    {
        _store.Publish(1, Files());
        await Reader().RefreshAsync(default);
        var prompt = _state.Active!.Find(Look)!;
        (prompt.Variables.Count, prompt.EnableTools, prompt.MaxTokens).Should().Be((0, false, 4096));
    }

    [Test]
    public async Task Nothing_is_read_from_an_index_that_is_not_signed_or_is_another_stores([Values] bool signed)
    {
        _store.Publish(1, Files(), signed: signed, target: signed ? "lite" : "brain");
        var act = () => Reader().RefreshAsync(default);
        (await act.Should().ThrowAsync<BrainFlowRefusedException>()).Which.Reason
            .Should().Be(signed ? BrainFlowReasons.WrongStore : BrainFlowReasons.BadSignature);
        _state.Active.Should().BeNull();
        _store.Asked.Should().Equal("production/index.json");
        _kept.Sets.Should().BeEmpty();
    }

    private static IEnumerable<TestCaseData> BadPrompts()
    {
        TestCaseData Case(string name, string file, Action<JsonObject>? change = null) => new TestCaseData(file, change).SetArgDisplayNames(name);
        var good = File("Secret look");
        yield return Case("no front matter", "Secret look");
        yield return Case("no version", "---\nmaxTokens: 5\n---\nSecret look");
        yield return Case("unknown key", File("Secret look", extra: "secret: x\n"));
        yield return Case("key twice", File("Secret look", extra: "version: 2\n"));
        yield return Case("bad number", File("Secret look", extra: "maxTokens: many\n"));
        yield return Case("bad flag", File("Secret look", extra: "enableTools: yes\n"));
        yield return Case("bad variable", File("Secret look", extra: "variables: a b\n"));
        yield return Case("empty", File(" \n"));
        yield return Case("too large", File(new string('x', 64 * 1024)));
        yield return Case("wrong size", good, p => p[Look]!["size"] = 5);
        yield return Case("wrong hash", good, p => p[Look]!["sha256"] = new string('0', 64));
        yield return Case("other path", good, p => p[Look]!["path"] = "prompts/tester/other.md");
        yield return Case("not an entry", good, p => p[Look] = "x");
    }

    [TestCaseSource(nameof(BadPrompts))]
    public async Task A_bad_prompt_takes_out_only_itself_and_the_log_has_its_name_only(string file, Action<JsonObject>? change)
    {
        var files = Files();
        files[Look] = file;
        _store.Publish(1, files, change);

        await Reader().RefreshAsync(default);

        Body(Look).Should().BeNull();
        Body(Role).Should().Be("Secret role");
        _logs.Text.Should().Contain(Look).And.NotContain("Secret");
        _logs.Text.Should().NotContain("xxx");
    }

    [Test]
    public async Task An_object_that_is_not_there_is_tried_again_and_the_others_are_not()
    {
        var files = Files();
        _store.Publish(1, files);
        var key = $"production/{PathOf(Look, files[Look])}";
        _store.Objects.Remove(key, out var bytes);
        await Reader().RefreshAsync(default);
        _state.Active!.Unavailable.Should().Equal(Look);

        _store.Objects[key] = bytes!;
        _store.Asked.Clear();
        await Reader().RefreshAsync(default);
        Body(Look).Should().Be("Secret look");
        _store.Asked.Should().Equal("production/index.json", key);
    }

    [Test]
    public async Task An_object_with_other_bytes_is_refused()
    {
        var files = Files();
        _store.Publish(1, files);
        _store.Objects[$"production/{PathOf(Look, files[Look])}"] = Encoding.UTF8.GetBytes(File("Secret took"));
        await Reader().RefreshAsync(default);
        Body(Look).Should().BeNull();
        _kept.Texts.Should().HaveCount(1, "only what the index lists is kept");
    }

    [Test]
    public async Task A_new_index_is_used_without_a_restart_and_a_set_in_use_does_not_change()
    {
        _store.Publish(1, Files());
        await Reader().RefreshAsync(default);
        var inUse = _state.Active!;

        _store.Publish(2, Files(look: "Secret new look"));
        _store.Asked.Clear();
        await Reader().RefreshAsync(default);

        Body(Look).Should().Be("Secret new look");
        inUse.Find(Look)!.Body.Should().Be("Secret look");
        _store.Asked.Should().HaveCount(2, "the unchanged prompt is not read again");
    }

    [Test]
    public async Task An_unchanged_index_reads_nothing_more()
    {
        _store.Publish(1, Files());
        await Reader().RefreshAsync(default);
        var set = _state.Active;
        _store.Asked.Clear();
        await Reader().RefreshAsync(default);
        _store.Asked.Should().Equal("production/index.json");
        _state.Active.Should().BeSameAs(set);
    }

    [Test]
    public async Task A_restart_without_the_store_uses_the_kept_copy_and_still_refuses_a_lower_number()
    {
        _store.Publish(5, Files());
        await Reader().RefreshAsync(default);

        _state = new PublishedPromptState();
        _store.Asked.Clear();
        await Reader().LoadKeptAsync(default);
        Body(Look).Should().Be("Secret look");
        _store.Asked.Should().BeEmpty();

        _store.Publish(4, Files(look: "Secret old look"));
        var act = () => Reader().RefreshAsync(default);
        (await act.Should().ThrowAsync<BrainFlowRefusedException>()).Which.Reason.Should().Be(BrainFlowReasons.IndexWentBack);
        Body(Look).Should().Be("Secret look");

        _store.Publish(5, Files(look: "Secret other look"));
        (await act.Should().ThrowAsync<BrainFlowRefusedException>()).Which.Reason.Should().Be(BrainFlowReasons.IndexChanged);
    }

    private static IEnumerable<TestCaseData> DamagedSets()
    {
        TestCaseData Case(string name, string reason, Func<KeptPromptSet, KeptPromptSet, KeptPromptSet> damage)
            => new TestCaseData(reason, damage).SetArgDisplayNames(name);
        yield return Case("an older envelope", BrainFlowReasons.IndexWentBack, (older, last) => last with { Envelope = older.Envelope });
        yield return Case("an older number", BrainFlowReasons.IndexChanged, (older, last) => last with { Seq = older.Seq, Envelope = older.Envelope });
        yield return Case("another signature", BrainFlowReasons.BadSignature, (older, last) => last with { Envelope = WithSignatureOf(older.Envelope, last.Envelope) });
        yield return Case("not an envelope", BrainFlowReasons.BadIndex, (_, last) => last with { Envelope = last.Envelope[..40] });
    }

    private static string WithSignatureOf(string other, string envelope)
    {
        var changed = JsonNode.Parse(envelope)!;
        changed["signatures"] = JsonNode.Parse(other)!["signatures"]!.DeepClone();
        return changed.ToJsonString();
    }

    [TestCaseSource(nameof(DamagedSets))]
    public async Task A_restart_on_a_damaged_kept_envelope_uses_nothing_until_the_store_is_read(
        string reason, Func<KeptPromptSet, KeptPromptSet, KeptPromptSet> damage)
    {
        _store.Publish(1, Files(look: "Secret old look"));
        await Reader().RefreshAsync(default);
        var older = _kept.Sets["production"];
        _store.Publish(2, Files());
        await Reader().RefreshAsync(default);
        var last = _kept.Sets["production"];
        var damaged = damage(older, last);
        _kept.Sets["production"] = damaged;

        _state = new PublishedPromptState();
        var act = () => Reader().LoadKeptAsync(default);
        (await act.Should().ThrowAsync<BrainFlowRefusedException>()).Which.Reason.Should().Be(reason);
        _state.Active.Should().BeNull();

        await Reader().RefreshAsync(default);
        Body(Look).Should().Be("Secret look");
        _kept.Sets["production"].Should().Be(last, "reading the store repairs the row");
    }

    [Test]
    public async Task A_kept_copy_whose_key_was_retired_is_still_used()
    {
        _store.Publish(1, Files());
        await Reader().RefreshAsync(default);
        _state = new PublishedPromptState();
        await Reader(options: new BrainFlowStoreOptions()).LoadKeptAsync(default);
        Body(Look).Should().Be("Secret look");
    }

    [Test]
    public async Task Another_index_with_the_same_number_is_not_used_when_another_process_kept_its_own_first()
    {
        _store.Publish(1, Files());
        _kept.BeforeKeep = () => _kept.Sets["production"] = new KeptPromptSet(1, "another", "x");
        await Reader().RefreshAsync(default);
        _state.Active.Should().BeNull();
        _kept.Sets["production"].PayloadSha256.Should().Be("another");
    }

    [Test]
    public async Task A_damaged_kept_text_is_not_used_and_is_read_again()
    {
        _store.Publish(1, Files());
        await Reader().RefreshAsync(default);
        var sha256 = _state.Active!.Find(Look)!.Sha256;
        _kept.Texts[sha256] = Encoding.UTF8.GetBytes(File("Secret took"));

        _state = new PublishedPromptState();
        await Reader().LoadKeptAsync(default);
        Body(Look).Should().BeNull();
        await Reader().RefreshAsync(default);
        Body(Look).Should().Be("Secret look");
        StoreText.Sha256Of(_kept.Texts[sha256]).Should().Be(sha256);
    }

    [Test]
    public async Task A_store_that_goes_away_half_way_leaves_the_set_in_use()
    {
        _store.Publish(1, Files());
        await Reader().RefreshAsync(default);
        var next = Files(look: "Secret new look");
        _store.Publish(2, next);
        _store.DownAt = $"production/{PathOf(Look, next[Look])}";
        var act = () => Reader().RefreshAsync(default);
        await act.Should().ThrowAsync<BrainFlowRefusedException>();
        Body(Look).Should().Be("Secret look");
        _kept.Sets.Values.Single().Seq.Should().Be(1);
    }

    [Test]
    public async Task What_a_normal_build_kept_is_not_read_by_a_test_build()
    {
        _store.Publish(1, Files());
        await Reader().RefreshAsync(default);
        _state = new PublishedPromptState();
        var testBuild = new BrainFlowStoreOptions
        {
            PublicKeys = new Dictionary<string, string> { [BrainFlowStoreOptions.TestKeyId] = "x" },
        };
        await Reader(options: testBuild).LoadKeptAsync(default);
        _state.Active.Should().BeNull();
    }

    // ── the background refresh ──────────────────────────────────────────

    private PublishedPromptRefresher Refresher(BrainFlowStoreOptions? options = null)
        => new(Reader(options: options), _logs2);

    private readonly Logs<PublishedPromptRefresher> _logs2 = new();

    private static async Task Until(Func<bool> done)
    {
        for (var i = 0; i < 250 && !done(); i++) await Task.Delay(20);
        done().Should().BeTrue();
    }

    [Test]
    public async Task The_api_starts_on_the_kept_copy_and_picks_up_a_new_index_by_itself()
    {
        _store.Publish(1, Files());
        await Reader().RefreshAsync(default);
        _state = new PublishedPromptState();
        _store.Down = true;

        using var refresher = Refresher();
        await refresher.StartAsync(default);
        Body(Look).Should().Be("Secret look", "the kept copy is there before the first request");
        await Until(() => _state.LastFailure == BrainFlowReasons.Unreachable);

        _store.Publish(2, Files(look: "Secret new look"));
        _store.Down = false;
        await Until(() => Body(Look) == "Secret new look" && _state.LastFailure is null);
        await refresher.StopAsync(default);
        (_logs.Text + _logs2.Text).Should().NotContain("Secret");
    }

    [Test]
    public async Task Without_the_stores_settings_the_api_starts_and_says_which_are_missing()
    {
        using var refresher = Refresher(new BrainFlowStoreOptions { Missing = new[] { "TAMMA_BRAIN_FLOWS_RELAY_URL" } });
        await refresher.StartAsync(default);
        await Until(() => _state.LastFailure == BrainFlowReasons.NotConfigured);
        await refresher.StopAsync(default);
        _state.Active.Should().BeNull();
        _logs2.Text.Should().Contain("TAMMA_BRAIN_FLOWS_RELAY_URL");
    }

    private class Logs<T> : ILogger<T>
    {
        private readonly StringBuilder _text = new();
        public string Text { get { lock (_text) return _text.ToString(); } }
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
        public bool IsEnabled(LogLevel logLevel) => true;
        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
        {
            lock (_text) _text.AppendLine(formatter(state, exception)).AppendLine(exception?.ToString());
        }
    }

    private sealed class Logs : Logs<PublishedPromptReader>;
}
