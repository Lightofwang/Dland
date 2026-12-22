using System.IO;
using System.Text;
using System.Text.Json;
using Shima.Core;
using Shima.Plugins;

namespace PluginProbe;

internal static class SepTests
{
    private const string Manifest = """
        {"schemaVersion":1,"id":"test-quota","name":{"zh":"测试","en":"Test"},"summary":{"zh":"示例","en":"Sample"},
         "version":"1.0.0","runtime":{"kind":"file-snapshot","dataVersion":1},
         "slots":["right_split","expanded_card"],"permissions":{"actions":[]}}
        """;
    private const string Frame = """
        {"activityId":"test","seq":1,"observedAt":"2026-12-22T06:32:00Z","leaseSeconds":900,"summary":"ok"}
        """;

    public static void Run()
    {
        var manifest = SepPayloadValidator.ParseManifest(Bytes(Manifest));
        PluginSnapshot Parse(string input) => SepPayloadValidator.ParseSnapshot(Bytes(input), manifest);
        static string Add(string field) => Frame[..^1] + "," + field + "}";
        static string Card(string block) => Add("\"card\":{\"blocks\":[" + block + "]}");
        foreach (var invalid in new[] { Manifest.Replace("test-quota", "../bad"), Manifest.Replace("test-quota", "a"),
            Manifest.Replace("schemaVersion\":1", "schemaVersion\":2"), Manifest.Replace("[]", "[\"invoke\"]") })
            Reject(() => SepPayloadValidator.ParseManifest(Bytes(invalid)), "manifest");

        Reject(() => Parse(Frame.Replace("summary", "alt")), "missing summary");
        Reject(() => Parse(Frame.Replace("ok", " ")), "blank summary");
        Reject(() => Parse(Add("\"compact\":{}")), "undeclared compact");
        Reject(() => Parse(Add("\"seq\":2")), "duplicate key");
        Reject(() => Parse(Add("\"nested\":{\"x\":1,\"\\u0078\":2}")), "nested escaped duplicate");
        Reject(() => Parse(Add("\"value\":1e999")), "overflow");
        Reject(() => Parse(Add("\"value\":NaN")), "NaN");
        var malformed = Bytes(Frame);
        malformed[^3] = 0xff;
        Reject(() => SepPayloadValidator.ParseSnapshot(malformed, manifest), "malformed UTF-8");
        Reject(() => Parse(Add("\"ext\":" + new string('[', 12) + new string(']', 12))), "depth");
        Reject(() => Parse(Frame.PadRight(65537)), "byte limit");
        Reject(() => Parse(Frame.Replace("ok", new string('中', 1025))), "long text");
        Reject(() => Parse(Card(string.Join(",", Enumerable.Repeat("""{"type":"unknown"}""", 7)))), "block count");
        Reject(() => Parse(Card("""{"type":"progress_bar","label":"x","value":1.01}""")), "range");
        Reject(() => SepPayloadValidator.ParseSnapshot(Bytes(Add(""" "rightSplit":{"text":"1"} """)),
            manifest with { Slots = ["expanded_card"] }), "undeclared right");
        Assert(Parse(Frame.PadRight(65536)).Summary == "ok", "64 KiB inclusive");
        Assert(Parse(Frame.Replace("900", "1")).LeaseSeconds == 30 &&
            Parse(Frame.Replace("900", "4000")).LeaseSeconds == 3600, "lease clamp");
        var unknown = Parse(Card("""{"type":"future"},{"type":"actions","items":[{"kind":"external"},{"kind":"invoke","id":"refresh"}]}"""));
        Assert(unknown.Blocks.IsEmpty && unknown.Summary == "ok", "summary fallback, hidden actions");
        var valid = Parse(Card("""
            {"type":"header","icon":"bad.svg","title":"Test"},
            {"type":"progress_bar","value":0.74,"label":"left"},
            {"type":"text","content":"ok","muted":true}
            """));
        Assert(valid.Blocks is [PluginHeader { Icon: null }, PluginProgress { Value: 0.74 }, PluginText { Muted: true }],
            "native blocks, SVG filtered");
        Assert(!PluginIconLoader.IsPngPath("../bad.png") && !PluginIconLoader.IsPngPath("xx:yy.png") &&
            !PluginIconLoader.IsPngPath("icons/con.png") && PluginIconLoader.IsPngPath("icons/test.png"), "icon path");
        var clock = new TestClock(valid.ObservedAt.AddSeconds(300));
        var tracker = new PluginFreshnessTracker(clock);
        Assert(tracker.TryAccept(valid) && tracker.TimeToNextTransition == TimeSpan.FromSeconds(600), "initial age");
        clock.Advance(300);
        Assert(!tracker.TryAccept(valid) && tracker.TimeToNextTransition == TimeSpan.FromSeconds(300), "duplicate no renewal");
        var next = valid with { Seq = 2, ObservedAt = clock.GetUtcNow() };
        Assert(!tracker.TryAccept(next with { ActivityId = "other" }), "fixed activity");
        Assert(tracker.TryAccept(next) && tracker.TimeToNextTransition == TimeSpan.FromSeconds(900), "identical value renewal");
        clock.Advance(900);
        Assert(tracker.Freshness == PluginFreshness.Stale, "stale threshold");
        clock.Sleep(900);
        tracker.Resume();
        Assert(tracker.Freshness == PluginFreshness.Expired && tracker.TimeToNextTransition == null, "resume expiry");

        var dir = Directory.CreateTempSubdirectory("ShimaSep-");
        try
        {
            var grants = new PluginGrantStore(dir.FullName);
            Assert(!grants.IsGranted("instance", "source", "digest"), "missing denied");
            grants.SetGranted("instance", "source", "digest", true);
            Assert(grants.IsGranted("instance", "source", "digest") &&
                !grants.IsGranted("other", "source", "digest") && !grants.IsGranted("instance", "other", "digest") &&
                !grants.IsGranted("instance", "source", "other"), "bind identity, source, digest");
            grants.SetGranted("instance", "source", "digest", false);
            Assert(!grants.IsGranted("instance", "source", "digest"), "revoked");
            AtomicFile.WriteText(Path.Combine(dir.FullName, "plugin-grants.json"), "{");
            Assert(!grants.IsGranted("instance", "source", "digest"), "corrupt denied");

            var iconPath = Path.Combine(dir.FullName, "sample.png");
            byte[] png = Convert.FromBase64String("iVBORw0KGgoAAAANSUhEUgAAAAEAAAABCAQAAAC1HAwCAAAAC0lEQVR42mNk+A8AAQUBAScY42YAAAAASUVORK5CYII=");
            File.WriteAllBytes(iconPath, png);
            Assert(PluginIconLoader.LoadPng(dir.FullName, "sample.png") is { PixelWidth: 1, IsFrozen: true }, "PNG decoded");
            png[19] = 65;
            File.WriteAllBytes(iconPath, png);
            Assert(PluginIconLoader.LoadPng(dir.FullName, "sample.png") is null, "oversize dimension");
            png[19] = 1;
            Array.Resize(ref png, 16 * 1024 + 1);
            File.WriteAllBytes(iconPath, png);
            Assert(PluginIconLoader.LoadPng(dir.FullName, "sample.png") is null, "oversize icon file");

            var path = Path.Combine(dir.FullName, "snapshot.json");
            AtomicFile.WriteText(path, Frame);
            using var first = new ManualResetEventSlim();
            using var second = new ManualResetEventSlim();
            using var watcher = new PluginFileSnapshotSource(path, manifest, snapshot =>
            {
                if (snapshot.Seq == 1) first.Set();
                if (snapshot.Seq == 2) second.Set();
            });
            watcher.Start();
            Assert(first.Wait(5000), "initial file read");
            AtomicFile.WriteText(path, Frame.Replace("seq\":1", "seq\":2"));
            Assert(second.Wait(5000), "atomic replacement detected");
        }
        finally
        {
            dir.Delete(recursive: true);
        }
    }

    private sealed class TestClock(DateTimeOffset initial) : TimeProvider
    {
        private long _elapsed;
        private DateTimeOffset _now = initial;
        public override DateTimeOffset GetUtcNow() => _now;
        public override long TimestampFrequency => 1;
        public override long GetTimestamp() => _elapsed;
        public void Advance(long seconds) { _elapsed += seconds; Sleep(seconds); }
        public void Sleep(long seconds) => _now = _now.AddSeconds(seconds);
    }

    private static byte[] Bytes(string value) => Encoding.UTF8.GetBytes(value);

    private static void Reject(Action parse, string label)
    {
        try { parse(); }
        catch (JsonException) { Assert(true, label); return; }
        throw new InvalidOperationException("Unexpected SEP acceptance: " + label);
    }

    private static void Assert(bool success, string label)
    {
        if (!success) throw new InvalidOperationException("SEP: " + label);
        Console.WriteLine("PASS SEP " + label);
    }
}
