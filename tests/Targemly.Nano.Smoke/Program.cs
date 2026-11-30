// SPDX-License-Identifier: AGPL-3.0-only
using Targemly.Core;
using Targemly.Translation;

static void Check(bool condition, string name) { if (!condition) throw new Exception(name); }
var prompt = NanoPrompt.Build("I need a minute.", "Alone.", "female");
Check(prompt.EndsWith("السياق: Alone.\n\nنوع المتكلم المؤكد: ست\n\nالجملة المطلوب ترجمتها: I need a minute."), "Prompt layout");
Check(!NanoPrompt.Build("Hello.").Contains("نوع المتكلم المؤكد"), "Unknown speaker");
Check(NanoPrompt.ExpectedTemplate(prompt).StartsWith("<|begin_of_text|><|ifm|im_start|>user\n"), "Template start");
Check(NanoPrompt.ExpectedTemplate(prompt).EndsWith("<ifm|think_faster>\n"), "Template end");
Check(NanoPrompt.ReadAnswer("""{"choices":[{"finish_reason":"stop","message":{"content":"أنا خلصت."}}]}""") == "أنا خلصت.", "Plain translation");
foreach (var bad in new[] {
    """{"choices":[{"finish_reason":"length","message":{"content":"أنا خلصت."}}]}""",
    """{"choices":[{"finish_reason":"stop","message":{"content":"Hello."}}]}""",
    """{"choices":[{"finish_reason":"stop","message":{"content":"<think>أنا خلصت."}}]}""",
    """{"choices":[]}""",
    """{"choices":[null]}""",
    """{"choices":[{"finish_reason":"stop","message":{"content":null}}]}""",
    """{"choices":[{"finish_reason":123}]}""",
    """{}"""
})
{
    bool rejected = false;
    try { NanoPrompt.ReadAnswer(bad); } catch (TranslatorException) { rejected = true; }
    Check(rejected, "Invalid result rejected");
}
// Cumulative changes must trigger OCR even when individual frame changes are small.
long now = 0;
var scheduler = new ReadScheduler(maxReuse: 4, maxReuseMs: 550, clock: () => now,
    maxEmptyReuseMs: 300, compareToLastRead: true);
Check(!scheduler.Plan([0]).Reuse, "Initial OCR");
scheduler.Record("");
now = 50;
Check(scheduler.Plan([10]).Reuse, "Small frame change reused");
now = 100;
Check(!scheduler.Plan([20]).Reuse, "Cumulative visual change triggers OCR");
scheduler.Record("");
now = 399;
Check(scheduler.Plan([20]).Reuse, "Unchanged blank within budget");
now = 400;
Check(!scheduler.Plan([20]).Reuse, "Blank OCR refresh deadline");
scheduler.Record("Hello.");
now = 700;
Check(scheduler.Plan([20]).Reuse, "Stable recognized text keeps longer reuse budget");
now = 950;
Check(!scheduler.Plan([20]).Reuse, "Recognized text refresh deadline");
var stable = new SubtitleStabilizer(clock: () => now);
Check(stable.Feed("I need a minute", freshObservation: true).Kind == StabilizerKind.None, "First incomplete read");
Check(stable.HasPendingCandidate, "Incomplete read pending");
Check(stable.Feed("I need a minute", freshObservation: false).Kind == StabilizerKind.None, "Cached OCR is not a second observation");
Check(stable.Feed("I need a minute", freshObservation: true).Kind == StabilizerKind.Translate, "Second fresh read confirms");
Check(!stable.HasPendingCandidate, "Confirmed source no longer pending");
// Replay the reported typewriter OCR fragments with a deterministic clock.
// Growing prefixes must not be accepted as separate complete captions.
long revealClock = 0;
var progressive = new SubtitleStabilizer(clock: () => revealClock) { AdaptiveProgressiveText = true };
foreach (var (at, fragment) in new (long, string)[]
{
    (0, "ltls the re"),
    (193, "ltls the remot"),
    (372, "ltls the remote to"),
    (545, "ltls the remote to my d"),
    (627, "Itis the remote to my dad'"),
    (745, "Itis the remote to my dad's T"),
})
{
    revealClock = at;
    Check(progressive.Feed(fragment).Kind == StabilizerKind.None, "Growing OCR fragment not published: " + fragment);
}
revealClock = 850;
var completedReveal = progressive.Feed("Itis the remote to my dad's TV.");
Check(completedReveal == StabilizerAction.Translate("Itis the remote to my dad's TV."), "Complete remote caption immediately accepted");
revealClock = 920;
Check(progressive.Feed("Itis the remote to my dad's T").Kind == StabilizerKind.None, "Clipped TV reread cannot replace full caption");
revealClock = 1000;
Check(progressive.Feed("Itis the remote to my dad's TV.").Kind == StabilizerKind.None, "Complete remote caption not duplicated");

progressive.Reset();
revealClock = 2000;
Check(progressive.Feed("Stay close to me u").Kind == StabilizerKind.None, "Stay close prefix held");
revealClock = 2150;
Check(progressive.Feed("Stay close to me until t").Kind == StabilizerKind.None, "Growing last word resets quiet timer");
revealClock = 2250;
Check(progressive.Feed("Stay close to me until then, ok?") ==
    StabilizerAction.Translate("Stay close to me until then, ok?"), "Stay close complete caption immediately accepted");

// A game without terminal punctuation is still supported; no infinite wait.
progressive.Reset();
revealClock = 3000;
Check(progressive.Feed("I need a minute").Kind == StabilizerKind.None, "Unpunctuated candidate starts waiting");
revealClock = 3100;
Check(progressive.Feed("I need a minute").Kind == StabilizerKind.None, "Repeated frame before quiet interval is held");
revealClock = 3280;
Check(progressive.Feed("I need a minute", freshObservation: false).Kind == StabilizerKind.None, "Cached OCR cannot release quiet candidate");
Check(progressive.Feed("I need a minute").Kind == StabilizerKind.Translate, "Stable unpunctuated line released after quiet interval");

progressive.Reset();
revealClock = 4000;
Check(progressive.Feed("Hello there.").Kind == StabilizerKind.Translate, "Ordinary complete caption still fast path");

// A slow reveal can pause longer than the quiet interval. If the partial line
// was already sent, the completed word must be accepted, not WorseReread.
progressive.Reset();
revealClock = 5000;
progressive.Feed("Itis the remote to my dad's T");
revealClock = 5280;
Check(progressive.Feed("Itis the remote to my dad's T").Kind == StabilizerKind.Translate, "Quiet partial fallback");
revealClock = 5350;
Check(progressive.Feed("Itis the remote to my dad's TV.") ==
    StabilizerAction.Translate("Itis the remote to my dad's TV."), "Last word completion overrides fuzzy deduplication");
Check(TextMatch.IsProgressiveExtension("Itis the remote to my dad's TV.", "Itis the remote to my dad's T"), "Character-level extension");
Check(!TextMatch.IsProgressiveExtension("Go now. Go away.", "Go now."), "Completed prior sentence is not a progressive prefix");

// The actual final recording had no terminal period in its OCR result.
progressive.Reset();
revealClock = 6000;
Check(progressive.Feed("Itis the remote to my dad'").Kind == StabilizerKind.None, "Recording partial held");
revealClock = 6218;
Check(progressive.Feed("Itis the remote to my dad's TV").Kind == StabilizerKind.None, "Recording final read starts its own quiet interval");
revealClock = 6498;
Check(progressive.Feed("Itis the remote to my dad's TV") ==
    StabilizerAction.Translate("Itis the remote to my dad's TV"), "Recording final read accepted without punctuation");
revealClock = 6600;
Check(progressive.Feed("Itis the remote to my dad's TV.").Kind == StabilizerKind.None, "Punctuation-only change does not translate twice");

var pendingScheduler = new ReadScheduler(maxReuse: 4, maxReuseMs: 550, clock: () => now, maxPendingReuseMs: 120);
pendingScheduler.Plan([0]);
pendingScheduler.Record("I need a minute");
now += 119;
Check(pendingScheduler.Plan([0], pendingConfirmation: true).Reuse, "Pending budget not reached");
now++;
Check(!pendingScheduler.Plan([0], pendingConfirmation: true).Reuse, "Pending source receives fresh OCR");
// Pixel-for-pixel equivalence to direct neighborhood evaluation, including pooled-buffer reuse.
var random = new Random(42);
for (int pass = 0; pass < 20; pass++)
{
    int width = 9 + pass, height = 7 + pass % 5, stride = width * 4 + 8;
    var pixels = new byte[stride * height];
    random.NextBytes(pixels);
    for (int y = 0; y < height; y++)
        for (int x = 0; x < width; x += 3)
            pixels.AsSpan(y * stride + x * 4, 3).Fill(240);
    var input = new Frame(pixels, width, height, stride);
    int radius = pass % 6;
    var actual = TextImage.WhiteTextOnly(input, radius);
    for (int y = 0; y < height; y++)
        for (int x = 0; x < width; x++)
        {
            int i = y * stride + x * 4;
            int min = Math.Min(pixels[i], Math.Min(pixels[i+1], pixels[i+2]));
            int max = Math.Max(pixels[i], Math.Max(pixels[i+1], pixels[i+2]));
            bool hasDark = false;
            for (int yy = Math.Max(0,y-radius); yy <= Math.Min(height-1,y+radius); yy++)
                for (int xx = Math.Max(0,x-radius); xx <= Math.Min(width-1,x+radius); xx++)
                {
                    int at = yy * stride + xx * 4;
                    hasDark |= (pixels[at+2]*3 + pixels[at+1]*6 + pixels[at])/10 < 110;
                }
            byte expected = (byte)(min >= 200 && max-min <= 45 && hasDark ? 0 : 255);
            int dest = y * actual.Stride + x * 4;
            Check(actual.Pixels[dest] == expected && actual.Pixels[dest+1] == expected &&
                actual.Pixels[dest+2] == expected && actual.Pixels[dest+3] == 255, "WhiteTextOnly equivalence");
        }
}
// Compare optimized scaling against the original coordinate calculation on padded input.
for (int pass = 0; pass < 12; pass++)
{
    int width = 1 + pass, height = 1 + pass % 4, stride = width * 4 + 8;
    var pixels = new byte[stride * height];
    random.NextBytes(pixels);
    var input = new Frame(pixels, width, height, stride);
    foreach (int factor in new[] { 1, 2, 3 })
    {
        var actual = input.Scaled(factor);
        for (int y = 0; y < actual.Height; y++)
            for (int x = 0; x < actual.Width; x++)
            {
                double sx = Math.Clamp((x + 0.5) / factor - 0.5, 0, width - 1);
                double sy = Math.Clamp((y + 0.5) / factor - 0.5, 0, height - 1);
                int x0 = (int)sx, y0 = (int)sy;
                int x1 = Math.Min(x0 + 1, width - 1), y1 = Math.Min(y0 + 1, height - 1);
                for (int c = 0; c < 4; c++)
                {
                    double P(int xx, int yy) => pixels[yy * stride + xx * 4 + c];
                    var top = P(x0, y0) + (P(x1, y0) - P(x0, y0)) * (sx - x0);
                    var bottom = P(x0, y1) + (P(x1, y1) - P(x0, y1)) * (sx - x0);
                    Check(actual.Pixels[y * actual.Stride + x * 4 + c] ==
                        (byte)Math.Round(top + (bottom - top) * (sy - y0)), "Scaled pixel equivalence");
                }
            }
    }
    var region = new CropRegion(0.1, 0.9, 0.15, 0.8);
    var buffer = new byte[LiveZoneFrameSignature.SampleCount];
    buffer.AsSpan().Fill(255);
    LiveZoneFrameSignature.Sample(input, region, buffer);
    Check(buffer.SequenceEqual(LiveZoneFrameSignature.Sample(input, region)), "Reusable signature");
    LiveZoneFrameSignature.Sample(input, new CropRegion(0.5, 0.5, 0.5, 0.5), buffer);
    Check(buffer.All(b => b == 0), "Empty ROI clears reused signature");
}
Check(ReadingFallback.FirstLines(Frame.Blank(0, 0), _ => throw new Exception("Empty frame OCR")).Lines.Count == 0,
    "Empty frames do not invoke OCR");
// Reset must forget previously displayed metadata and reject a late completion.
var fakeReader = new AuditReader { Text = "Hello there." };
var fakeSender = new AuditSender();
var fakeTranslator = new AuditTranslator();
var pipeline = new SubtitlePipeline(fakeReader, fakeTranslator, fakeSender,
    synchronizeWithVisibleText: true) { PreferCurrentSubtitle = true };
var tinyFrame = Frame.Blank(64, 48);
var fullRegion = new CropRegion(0, 1, 0, 1);
await pipeline.ProcessAsync(tinyFrame, fullRegion);
await fakeTranslator.Started.Task.WaitAsync(TimeSpan.FromSeconds(5));
pipeline.Reset();
fakeTranslator.Result.SetResult("أهلا بيك.");
await pipeline.WaitForTranslationsAsync().WaitAsync(TimeSpan.FromSeconds(5));
Check(fakeSender.Sent == 0 && pipeline.LastPair is null && pipeline.LastMetrics is null,
    "Reset discards late result");
await pipeline.ProcessAsync(tinyFrame, fullRegion);
await pipeline.WaitForTranslationsAsync().WaitAsync(TimeSpan.FromSeconds(5));
Check(fakeSender.Sent == 1 && pipeline.LastPair is not null, "New session translates same text");
pipeline.Reset();
Check(pipeline.LastPair is null && pipeline.LastMetrics is null && pipeline.LastBox is null,
    "Reset clears displayed metadata");
// Padded frames must not pass native row padding into packed OCR buffers.
var padded = new Frame([1, 2, 3, 4, 99, 99, 99, 99, 5, 6, 7, 8, 99, 99, 99, 99], 1, 2, 8);
var packedFrame = padded.Packed();
Check(packedFrame.Stride == 4 && packedFrame.Pixels.SequenceEqual(new byte[] {1,2,3,4,5,6,7,8}), "Packed BGRA removes padding");
Check(ReferenceEquals(packedFrame, packedFrame.Packed()), "Packed frame is reused without allocation");
bool invalidPointer = false;
try { Frame.Copy(IntPtr.Zero, 1, 1, 4); } catch (ArgumentNullException) { invalidPointer = true; }
Check(invalidPointer, "Null native frame pointer rejected");
var unicodeHistory = new SubtitleHistory();
unicodeHistory.Add("Hello", new string('x', SubtitleHistory.MaxTextLength - 1) + "😀");
Check(unicodeHistory.Entries[0].Translation.Length == SubtitleHistory.MaxTextLength - 1, "History clipping preserves UTF-16 pairs");
var testDirectory = Path.Combine(Path.GetTempPath(), "targemly-audit-" + Guid.NewGuid().ToString("N"));
Directory.CreateDirectory(testDirectory);
try
{
    var legacyFile = Path.Combine(testDirectory, "history.json");
    var databaseFile = Path.Combine(testDirectory, "archive.sqlite3");
    File.WriteAllText(legacyFile, "[]");
    using (var archive = new TranslationArchive(databaseFile, legacyFile))
    {
        archive.Append("First", "الأول", LineOrigin.Engine);
        Check(archive.Count == 1, "Invalid legacy root does not prevent archival");
    }
    var legacyJson = """{"entries":[{"id":1,"source":"Old","translation":"قديم","date":"2026-01-01T00:00:00Z","origin":"engine"}]}""";
    File.WriteAllText(legacyFile, legacyJson);
    using (var archive = new TranslationArchive(databaseFile, legacyFile))
        Check(archive.Count == 2, "Repaired legacy history imported");
    using (var archive = new TranslationArchive(databaseFile, legacyFile))
        Check(archive.Count == 2, "Legacy import remains idempotent");
    Check(File.ReadAllText(legacyFile) == legacyJson, "Legacy history remains untouched");
}
finally { Directory.Delete(testDirectory, recursive: true); }
// Real loopback SSE test: snapshot precedes live messages; queued clear cannot
// overtake subtitle/zone events; a stopped listener cannot be restarted by a late client.
using (var server = new SubtitleServer(port: 0, pingInterval: TimeSpan.FromMinutes(1)))
{
    int port = await server.StartAsync();
    Check(await server.StartAsync() == port, "SSE start is idempotent");
    server.SendSubtitle("قديم");
    using var tcp = new System.Net.Sockets.TcpClient();
    await tcp.ConnectAsync(System.Net.IPAddress.Loopback, port);
    using var stream = tcp.GetStream();
    await stream.WriteAsync(System.Text.Encoding.ASCII.GetBytes($"GET /events HTTP/1.1\r\nHost: localhost:{port}\r\n\r\n"));
    using var lines = new StreamReader(stream);
    using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(5));
    async Task<string> NextEvent()
    {
        while (await lines.ReadLineAsync(deadline.Token) is { } line)
            if (line.StartsWith("event: ", StringComparison.Ordinal)) return line[7..];
        throw new Exception("Unexpected SSE disconnect");
    }
    Check(await NextEvent() == "subtitle", "SSE initial snapshot");
    server.SendSubtitle("جديد");
    server.Clear();
    server.SendZone(2, "مهمة", 5000, new TextBox(0, 0, 1, 1));
    server.ClearZone(2);
    foreach (var name in new[] { "subtitle", "clear", "zone", "zone-clear" })
        Check(await NextEvent() == name, "SSE FIFO: " + name);
    server.Stop();
    Check(server.ConnectedClients == 0, "SSE stop removes all clients");
}
// A slow disk must not create an unbounded chain of UI-history snapshots.
var written = new List<string>();
var firstWrite = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
using (var releaseWrite = new ManualResetEventSlim())
{
    var snapshots = new LatestSnapshotWriter<string>(value =>
    {
        if (value == "first")
        {
            firstWrite.TrySetResult(true);
            if (!releaseWrite.Wait(TimeSpan.FromSeconds(5))) throw new TimeoutException();
        }
        written.Add(value);
    });
    snapshots.Submit("first");
    await firstWrite.Task.WaitAsync(TimeSpan.FromSeconds(5));
    for (int i = 0; i < 100; i++) snapshots.Submit(i.ToString());
    var drained = snapshots.CompleteAsync();
    releaseWrite.Set();
    await drained.WaitAsync(TimeSpan.FromSeconds(5));
    Check(written.SequenceEqual(new[] { "first", "99" }), "Snapshot writer coalesces pending writes");
    bool closedWriter = false;
    try { snapshots.Submit("late"); } catch (ObjectDisposedException) { closedWriter = true; }
    Check(closedWriter, "Snapshot writer rejects work after completion");
}
var recovered = new List<string>();
var failedWrites = 0;
var recoveringWriter = new LatestSnapshotWriter<string>(value =>
{
    if (value == "fail") throw new IOException();
    recovered.Add(value);
}, _ => Interlocked.Increment(ref failedWrites));
recoveringWriter.Submit("fail");
await recoveringWriter.WaitAsync().WaitAsync(TimeSpan.FromSeconds(5));
recoveringWriter.Submit("recover");
await recoveringWriter.CompleteAsync().WaitAsync(TimeSpan.FromSeconds(5));
Check(failedWrites == 1 && recovered.SequenceEqual(new[] {"recover"}), "Snapshot writer recovers after write error");
// A backend that ignores cancellation must not publish a completed manual translation.
using (var cancelled = new CancellationTokenSource())
{
    var slow = new AuditTranslator();
    var request = RegionTranslation.TranslateOnceAsync(tinyFrame, fullRegion,
        new AuditReader { Text = "Hello there." }, slow, cancelled.Token);
    await slow.Started.Task.WaitAsync(TimeSpan.FromSeconds(5));
    cancelled.Cancel();
    slow.Result.SetResult("أهلا بيك.");
    bool ignored = false;
    try { await request.WaitAsync(TimeSpan.FromSeconds(5)); }
    catch (OperationCanceledException) { ignored = true; }
    Check(ignored, "Cancelled manual region never returns stale translation");
}
using (var cancelled = new CancellationTokenSource())
{
    var slow = new AuditTranslator();
    int progressCount = 0;
    var reading = new Reading(new[] { new TextLine("Hello there.", new TextBox(0.1, 0.1, 0.8, 0.2)) });
    var request = ScreenTranslation.TranslateAsync(reading, slow, _ => progressCount++, cancelled.Token);
    await slow.Started.Task.WaitAsync(TimeSpan.FromSeconds(5));
    cancelled.Cancel();
    slow.Result.SetResult("أهلا بيك.");
    bool ignored = false;
    try { await request.WaitAsync(TimeSpan.FromSeconds(5)); }
    catch (OperationCanceledException) { ignored = true; }
    Check(ignored && progressCount == 0, "Cancelled screen never publishes stale progress");
}
// Auto-region throttling and reader ownership belong to a capture source.
long locateClock = 0;
int scans = 0;
var locator = new AutoSubtitleLocator(() => new CountingReader(() => Interlocked.Increment(ref scans)),
    clock: () => locateClock);
await locator.OfferAsync(tinyFrame);
await locator.OfferAsync(tinyFrame);
Check(scans == 1, "Auto-region throttles duplicate frames");
locateClock = 999;
await locator.OfferAsync(tinyFrame);
Check(scans == 1, "Auto-region learning interval respected");
locateClock = 1000;
await locator.OfferAsync(tinyFrame);
Check(scans == 2, "Auto-region scan resumes at deadline");
var newLocator = new AutoSubtitleLocator(() => new CountingReader(() => Interlocked.Increment(ref scans)),
    clock: () => locateClock);
await newLocator.OfferAsync(tinyFrame);
Check(scans == 3 && newLocator.Current is null, "New source starts with independent locator state");
// OCR failure is not a successful empty observation, and must force a fresh read.
long readClock = 0;
var flaky = new FlakyAuditReader();
var captureSender = new AuditSender();
var readyTranslator = new AuditTranslator();
readyTranslator.Result.SetResult("أهلا بيك.");
var readPipeline = new SubtitlePipeline(flaky, readyTranslator, captureSender,
    new ReadScheduler(maxReuse: 20, maxReuseMs: 500, clock: () => readClock),
    clock: () => readClock, synchronizeWithVisibleText: true);
await readPipeline.ProcessAsync(tinyFrame, fullRegion);
await readPipeline.WaitForTranslationsAsync().WaitAsync(TimeSpan.FromSeconds(5));
Check(captureSender.Sent == 1 && flaky.Reads == 1, "Initial OCR publication");
readClock = 100;
await readPipeline.ProcessAsync(tinyFrame, fullRegion);
Check(flaky.Reads == 1, "Unchanged frame reuses OCR");
flaky.Fail = true;
readClock = 600;
await readPipeline.ProcessAsync(tinyFrame, fullRegion);
Check(flaky.Reads == 2 && readPipeline.LastPair is not null, "OCR failure retains subtitle");
flaky.Fail = false;
readClock = 601;
await readPipeline.ProcessAsync(tinyFrame, fullRegion);
Check(flaky.Reads == 3 && captureSender.Sent == 1, "OCR failure forces next fresh read");
// A reset while native OCR is in progress must not refill the next session cache.
var blocking = new BlockingAuditReader();
var resetSender = new AuditSender();
var resetPipeline = new SubtitlePipeline(blocking, readyTranslator, resetSender);
var pendingRead = resetPipeline.ProcessAsync(tinyFrame, fullRegion);
await blocking.Started.Task.WaitAsync(TimeSpan.FromSeconds(5));
resetPipeline.Reset();
blocking.Release.SetResult(true);
await pendingRead.WaitAsync(TimeSpan.FromSeconds(5));
await resetPipeline.WaitForTranslationsAsync().WaitAsync(TimeSpan.FromSeconds(5));
Check(resetSender.Sent == 0 && resetPipeline.LastPair is null, "Reset rejects stale native OCR");
await resetPipeline.ProcessAsync(tinyFrame, fullRegion);
await resetPipeline.WaitForTranslationsAsync().WaitAsync(TimeSpan.FromSeconds(5));
Check(resetSender.Sent == 1 && blocking.Reads == 2, "New session obtains fresh OCR");
// Characterize the original bounded FIFO/latest-only rules independently of OCR.
var waitingQueue = new SubtitleRequestQueue(SubtitlePipeline.MaxWaiting);
var evicted = new List<int>();
void RecordEviction(SubtitleRequest request, string reason) => evicted.Add(request.Number);
SubtitleRequest QueueRequest(int number, string source, int session = 1) => new(number, source, null, session);
SubtitleRequest? TakeQueue(int session = 1, int? visible = null, long at = 0, bool latest = false) =>
    waitingQueue.TakeNext(session, visible, at, SubtitlePipeline.LateResultMs, latest, (a, b) => a == b, RecordEviction);
waitingQueue.Enqueue(QueueRequest(1, "Open the door."), false, RecordEviction);
waitingQueue.Enqueue(QueueRequest(2, "Look behind you!"), false, RecordEviction);
waitingQueue.Enqueue(QueueRequest(3, "Take the sword."), false, RecordEviction);
Check(evicted.SequenceEqual(new[] {1}) && TakeQueue()?.Number == 2 && TakeQueue()?.Number == 3 && TakeQueue() is null,
    "FIFO queue is bounded and drops oldest");
waitingQueue.Enqueue(QueueRequest(4, "Open the door."), false, RecordEviction);
waitingQueue.Enqueue(QueueRequest(5, "Look behind you!"), true, RecordEviction);
Check(TakeQueue(visible: 5, latest: true)?.Number == 5 && TakeQueue() is null, "Latest-only queue retains newest");
waitingQueue.Enqueue(QueueRequest(6, "Old session.", session: 0), false, RecordEviction);
var expired = QueueRequest(7, "Expired subtitle.");
expired.LeftAt = 0;
waitingQueue.Enqueue(expired, false, RecordEviction);
Check(TakeQueue(at: SubtitlePipeline.LateResultMs + 1) is null, "Queue discards expired and old session work");
waitingQueue.Enqueue(QueueRequest(8, "Open the door."), false, RecordEviction);
waitingQueue.Enqueue(QueueRequest(9, "Look behind you!"), false, RecordEviction);
Check(TakeQueue(visible: 9, latest: true)?.Number == 9 && TakeQueue() is null, "Queue skips invisible work before inference");
var recall = new SubtitleRecall(2, 4000);
recall.Remember(1, "Anna: Hello.", "أهلا", 0);
Check(recall.WasRecentlyShown(TextMatch.Normalize("Hello."), 3999, value => value.Split(": ")[1]), "Named line recent before deadline");
Check(!recall.WasRecentlyShown(TextMatch.Normalize("Hello."), 4000, value => value.Split(": ")[1]), "Named line expires at deadline");
recall.Remember(2, "Already translated", null, 1);
Check(recall.Find("Already translated") is { Translation: null }, "Recall distinguishes non-display from miss");
recall.Remember(3, "Anna: Hello.", "أهلا بيكي", 2);
Check(recall.Find("Anna: Hello.") is { Number: 3, Translation: "أهلا بيكي" }, "Recall replaces revised translation");
recall.Remember(4, "Another line", "سطر تاني", 3);
Check(recall.Find("Already translated") is null, "Recall evicts oldest pair at capacity");
recall.Clear();
Check(recall.Find("Anna: Hello.") is null, "Recall clears on session reset");
var modelDirectory = Path.Combine(Path.GetTempPath(), "targemly-model-audit-" + Guid.NewGuid().ToString("N"));
Directory.CreateDirectory(modelDirectory);
try
{
    byte[] expected = [1, 2, 3, 4];
    var modelFile = new ModelFile("test.onnx", new Uri("https://example.invalid/model"), expected.Length,
        Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(expected)));
    var modelPath = Path.Combine(modelDirectory, modelFile.Name);
    File.WriteAllBytes(modelPath, new byte[expected.Length]);
    bool badHash = false;
    try { ModelStore.VerifyFile(modelPath, modelFile); } catch (InvalidDataException) { badHash = true; }
    Check(badHash, "Same-size corrupted model rejected");
    // An invalid Nano model must fail before attempting to launch a native process.
    using (var nano = new NanoRuntime(Path.Combine(modelDirectory, "nonexistent.exe"),
        modelPath, "Vulkan0", modelFile.Sha256))
    {
        bool refused = false;
        try { await nano.PrepareAsync(); }
        catch (TranslatorException error) when (error.Status == TranslatorStatus.EngineFailed) { refused = true; }
        Check(refused, "Nano rejects corrupted model before native launch");
    }
    foreach (var name in new[] { "../outside.onnx", "nested/../../outside.onnx", Path.GetFullPath(modelPath) })
    {
        bool rejected = false;
        try { _ = new ModelStore(modelDirectory, [modelFile with { Name = name }]); }
        catch (ArgumentException) { rejected = true; }
        Check(rejected, "Model manifest rejects escaping path");
    }
    using var transport = new HttpClient(new AuditModelTransport(expected));
    var store = new ModelStore(modelDirectory, [modelFile], transport);
    await store.DownloadAsync(null, CancellationToken.None);
    Check(File.ReadAllBytes(modelPath).SequenceEqual(expected), "Download repairs same-size corrupted file");
    File.Delete(modelPath);
    using var oversized = new HttpClient(new AuditModelTransport([1, 2, 3, 4, 5]));
    bool rejectedSize = false;
    try { await new ModelStore(modelDirectory, [modelFile], oversized).DownloadAsync(null, CancellationToken.None); }
    catch (InvalidDataException) { rejectedSize = true; }
    Check(rejectedSize && !File.Exists(modelPath), "Oversized response cannot be installed");
}
finally { Directory.Delete(modelDirectory, recursive: true); }
Check(SubtitleServer.HasLocalHost(["GET /obs HTTP/1.1", "Host: localhost:8791"], 8791), "Local OBS host accepted");
Check(!SubtitleServer.HasLocalHost(["GET /events HTTP/1.1", "Host: example.invalid:8791"], 8791), "Foreign host rejected");
Check(!SubtitleServer.HasLocalHost(["GET /events HTTP/1.1", "Host: localhost:8791", "Host: example.invalid"], 8791), "Duplicate Host rejected");
Check(!SubtitleServer.HasLocalHost(["GET /events HTTP/1.1", "Host: localhost:8792"], 8791), "Wrong port rejected");
// End-to-end pipeline test, with a recording backend instead of a real model:
long progressiveClock = 0;
var progressiveReader = new AuditReader();
var progressiveSender = new AuditSender();
var progressiveTranslator = new RecordingAuditTranslator();
var progressivePipeline = new SubtitlePipeline(progressiveReader, progressiveTranslator, progressiveSender,
    clock: () => progressiveClock, synchronizeWithVisibleText: true)
{
    AdaptiveProgressiveText = true,
    RequireFreshOcrConfirmation = true,
    PreferCurrentSubtitle = true
};
foreach (var (at, fragment) in new (long, string)[]
{
    (0, "Itis the remote to my dad'"),
    (118, "Itis the remote to my dad's T"),
    (218, "Itis the remote to my dad's TV"),
    (498, "Itis the remote to my dad's TV"),
    (600, "Itis the remote to my dad's TV.")
})
{
    progressiveClock = at;
    progressiveReader.Text = fragment;
    await progressivePipeline.ProcessAsync(tinyFrame, fullRegion);
    await progressivePipeline.WaitForTranslationsAsync().WaitAsync(TimeSpan.FromSeconds(5));
}
Check(progressiveTranslator.Sources.SequenceEqual(new[] { "Itis the remote to my dad's TV" }) &&
    progressiveSender.Sent == 1, "Progressive OCR reaches inference and display only once");

// Speculation starts before confirmation; even a completed result is private
// until the exact source is accepted by the stabilizer.
long specClock = 0;
var specReader = new AuditReader { Text = "Itis the remote to my dad's TV" };
var specSender = new AuditSender();
var specTranslator = new SpeculationAuditTranslator();
var specPipeline = new SubtitlePipeline(specReader, specTranslator, specSender,
    clock: () => specClock, synchronizeWithVisibleText: true)
{
    AdaptiveProgressiveText = true, SpeculateWhileStabilizing = true,
    RequireFreshOcrConfirmation = true, PreferCurrentSubtitle = true
};
await specPipeline.ProcessAsync(tinyFrame, fullRegion);
Check(specTranslator.Sources.IsEmpty, "No speculation from one fresh read");
specClock = 120;
await specPipeline.ProcessAsync(tinyFrame, fullRegion);
await specTranslator.Started.Task.WaitAsync(TimeSpan.FromSeconds(5));
Check(specSender.Sent == 0, "Tentative inference is not displayed");
specClock = 220;
specTranslator.Release.TrySetResult("دي الريموت بتاع التلفزيون بتاع بابا");
await specPipeline.WaitForTranslationsAsync().WaitAsync(TimeSpan.FromSeconds(5));
Check(specSender.Sent == 0, "Completed tentative result waits for confirmation");
specClock = 280;
await specPipeline.ProcessAsync(tinyFrame, fullRegion);
await specPipeline.WaitForTranslationsAsync().WaitAsync(TimeSpan.FromSeconds(5));
Check(specSender.Sent == 1 && specTranslator.Sources.Count == 1, "Exact confirmation reuses speculative inference once");
Check(specPipeline.LastMetrics?.TotalMs == 160, "Speculative metrics include wait since observed source frame");

// A changed candidate discards the old result even when the backend ignores
// cancellation. The confirmed request must not enter inference in parallel.
specClock = 1000;
var changedReader = new AuditReader { Text = "Stay close to me" };
var changedSender = new AuditSender();
var changedTranslator = new SpeculationAuditTranslator();
var changedPipeline = new SubtitlePipeline(changedReader, changedTranslator, changedSender,
    clock: () => specClock, synchronizeWithVisibleText: true)
{
    AdaptiveProgressiveText = true, SpeculateWhileStabilizing = true,
    RequireFreshOcrConfirmation = true, PreferCurrentSubtitle = true
};
await changedPipeline.ProcessAsync(tinyFrame, fullRegion);
specClock = 1120;
await changedPipeline.ProcessAsync(tinyFrame, fullRegion);
await changedTranslator.Started.Task.WaitAsync(TimeSpan.FromSeconds(5));
specClock = 1170;
changedReader.Text = "Stay close to me until then, ok?";
await changedPipeline.ProcessAsync(tinyFrame, fullRegion);
Check(changedTranslator.FirstToken.IsCancellationRequested && changedSender.Sent == 0, "Changed source cancels speculation without publication");
Check(changedTranslator.Sources.Count == 1, "One engine invocation while stale work drains");
changedTranslator.Release.TrySetResult("خليك قريب مني");
await changedPipeline.WaitForTranslationsAsync().WaitAsync(TimeSpan.FromSeconds(5));
Check(changedTranslator.Sources.SequenceEqual(new[] { "Stay close to me", "Stay close to me until then, ok?" }) &&
    changedSender.Sent == 1 && changedPipeline.LastPair?.Source == changedReader.Text, "Only exact new caption can publish after cancellation");

// A new incomplete source retires an old in-flight result before the
// new source becomes translation-ready; cancellation is not tied to enqueue.
long syncClock = 0;
var syncReader = new AuditReader { Text = "Hello there." };
var syncSender = new AuditSender();
var syncTranslator = new SpeculationAuditTranslator();
var syncPipeline = new SubtitlePipeline(syncReader, syncTranslator, syncSender,
    clock: () => syncClock, synchronizeWithVisibleText: true)
{
    AdaptiveProgressiveText = true, RequireFreshOcrConfirmation = true, PreferCurrentSubtitle = true
};
await syncPipeline.ProcessAsync(tinyFrame, fullRegion);
await syncTranslator.Started.Task.WaitAsync(TimeSpan.FromSeconds(5));
syncClock = 100;
syncReader.Text = "We should keep a look-out";
await syncPipeline.ProcessAsync(tinyFrame, fullRegion);
Check(!syncTranslator.FirstToken.IsCancellationRequested, "One uncertain reading does not retire the old source");
syncClock = 200;
await syncPipeline.ProcessAsync(tinyFrame, fullRegion);
Check(syncTranslator.FirstToken.IsCancellationRequested && syncSender.Cleared > 0, "Corroborated new source retires previous inference before confirmation");
syncTranslator.Release.TrySetResult("أهلا");
await syncPipeline.WaitForTranslationsAsync().WaitAsync(TimeSpan.FromSeconds(5));
Check(syncSender.Sent == 0, "Retired result cannot publish even if native cancellation is ignored");
syncClock = 380;
await syncPipeline.ProcessAsync(tinyFrame, fullRegion);
await syncPipeline.WaitForTranslationsAsync().WaitAsync(TimeSpan.FromSeconds(5));
Check(syncSender.Sent == 1 && syncPipeline.LastPair?.Source == syncReader.Text, "Newest caption owns display");

var conflict = new SubtitleStabilizer { AdaptiveProgressiveText = true };
Check(conflict.Feed("I can stay here.").Kind == StabilizerKind.Translate, "First complete line");
Check(conflict.Feed("I can't stay here.").Kind == StabilizerKind.None, "One fuzzy conflicting read not enough");
Check(conflict.HasPendingCandidate, "Conflicting near-match demands fresh OCR");
Check(conflict.Feed("I can't stay here.", freshObservation: false).Kind == StabilizerKind.None, "Cached near-match not confirmation");
Check(conflict.Feed("I can't stay here.").Kind == StabilizerKind.Translate, "Confirmed negation is a new source, not duplicate");

// A strong OCR decision from an earlier frame is not fresh evidence.
var quickEvidence = new AuditReader { Text = "Itis the remote to my dad's T" };
var strongEvidence = new AuditReader { Text = "It is the remote to my dad's T" };
var evidenceReader = new HybridReader(quickEvidence, strongEvidence, () => 0)
{
    RequireFreshEvidence = true,
    LooksMisread = text => text.StartsWith("Itis", StringComparison.Ordinal)
};
Check(evidenceReader.Read(tinyFrame) == strongEvidence.Text && evidenceReader.StrongRuns == 1, "Initial strong evidence");
strongEvidence.Text = "It is the remote to my dad's TV.";
Check(evidenceReader.Read(tinyFrame) == strongEvidence.Text && evidenceReader.StrongRuns == 2, "Old strong OCR result cannot certify a new frame");

// Latest-frame backpressure: finish active A, jump directly to newest C,
// never run older B after C. Reset invalidates old delivery and worker leases.
var mailbox = new LatestFrameMailbox<string>();
var epoch = mailbox.Generation;
var lease = mailbox.Offer("A", 10, 10, epoch);
Check(lease.Kind == FrameGate.EntryKind.Enter, "First capture owns mailbox");
Check(mailbox.Offer("B", 20, 20, epoch).Kind == FrameGate.EntryKind.Busy, "Busy capture retained");
mailbox.Offer("C", 30, 30, epoch);
mailbox.Offer("out-of-order", 25, 35, epoch);
Check(mailbox.TakeNext(lease.Token, 40) == "C", "Newest capture wins without FIFO");
Check(!mailbox.WaitForIdleAsync().IsCompleted, "Drain remains active");
Check(mailbox.TakeNext(lease.Token, 50) is null && mailbox.WaitForIdleAsync().IsCompleted, "Idle after final frame");
var oldLease = mailbox.Offer("old", 60, 60, epoch);
mailbox.Reset();
Check(mailbox.Offer("old delivery", 70, 70, epoch).Kind == FrameGate.EntryKind.Busy, "Pre-reset delivery rejected");
var newLease = mailbox.Offer("new", 80, 80, mailbox.Generation);
mailbox.Offer("newest", 90, 90, mailbox.Generation);
Check(mailbox.TakeNext(oldLease.Token, 100) is null, "Old lease cannot consume new session");
Check(mailbox.TakeNext(newLease.Token, 100) == "newest", "New session retains its own work");
mailbox.TakeNext(newLease.Token, 110);
var stalled = mailbox.Offer("stalled", 120, 120, mailbox.Generation);
Check(mailbox.Offer("watchdog", 120 + FrameGate.DefaultStuckAfterMs, 120 + FrameGate.DefaultStuckAfterMs, mailbox.Generation).Kind == FrameGate.EntryKind.Stuck, "Existing watchdog detects stalled owner");
Check(mailbox.Offer("blocked", 20000, 20000, mailbox.Generation).Kind == FrameGate.EntryKind.Busy, "No overlapping OCR before replacement");
mailbox.Reset();

var cropReads = 0;
var cropReader = new SubtitleFrameReader(new CountingReader(() => cropReads++), new ReadScheduler(), () => 0);
var cropLock = new object();
await cropReader.ReadAsync(tinyFrame, fullRegion, 0, cropLock, () => true, () => false, _ => {});
await cropReader.ReadAsync(tinyFrame, fullRegion, 1, cropLock, () => true, () => false, _ => {});
Check(cropReads == 1, "Identical crop can reuse OCR");
await cropReader.ReadAsync(tinyFrame, new CropRegion(0.5, 1, 0, 1), 2, cropLock, () => true, () => false, _ => {});
Check(cropReads == 2, "Different crop invalidates old OCR evidence even with identical pixels");

// An old source ID may never regain ownership, even when the exact text
// returns (ABA). A displayed snapshot is valid only for its own revision.
var ownership = new LiveSubtitleLifecycle();
var ownerA = new SubtitleRequest(1, "Hello.", null, 1);
ownership.Confirm(ownerA);
Check(ownership.CanPublish(ownerA), "Current revision owns publication");
var showA = ownership.Publish(ownerA, "أهلا", LineOrigin.Engine, 15000);
Check(!ownership.CanPublish(ownerA) && ownership.IsCurrentDisplay(showA.Version), "One accepted publication");
var hideA = ownership.Retire(10)!;
Check(!ownership.Owns(ownerA) && !ownership.IsCurrentDisplay(showA.Version), "Retirement revokes source and queued display");
Check(ownership.RecallImmediatelyRetired("Hello.")?.Request == ownerA, "Immediate dropout may reuse accepted translation");
var ownerB = new SubtitleRequest(2, "Goodbye.", null, 1);
ownership.Confirm(ownerB);
Check(ownership.RecallImmediatelyRetired("Hello.") is null && !ownership.Owns(ownerA), "New source invalidates historical recall");
var showB = ownership.Publish(ownerB, "سلام", LineOrigin.Engine, 15000);
Check(!ownership.IsCurrentDisplay(hideA.Version) && ownership.IsCurrentDisplay(showB.Version), "Stale clear cannot erase newer display");
ownership.Retire(20);
var ownerAgain = new SubtitleRequest(3, "Hello.", null, 1);
ownership.Confirm(ownerAgain);
Check(!ownership.CanPublish(ownerA) && ownership.CanPublish(ownerAgain), "Same text new revision is not old request");
var resetDisplay = ownership.Reset(30);
Check(!ownership.CanPublish(ownerAgain) && ownership.IsCurrentDisplay(resetDisplay.Version), "Reset invalidates every old revision");

// Integration: A -> B -> A within restore window. The last A needs a new
// request/context, not a historical request ID or a replay of old translation.
long ownerClock = 0;
var ownerReader = new AuditReader { Text = "Hello there." };
var ownerSender = new AuditSender();
var ownerTranslator = new RecordingAuditTranslator();
var ownerPipeline = new SubtitlePipeline(ownerReader, ownerTranslator, ownerSender,
    clock: () => ownerClock, synchronizeWithVisibleText: true)
{
    AdaptiveProgressiveText = true, RequireFreshOcrConfirmation = true, PreferCurrentSubtitle = true
};
var displays = new List<LiveSubtitleDisplay>();
ownerPipeline.LiveDisplayChanged += displays.Add;
await ownerPipeline.ProcessAsync(tinyFrame, fullRegion);
await ownerPipeline.WaitForTranslationsAsync().WaitAsync(TimeSpan.FromSeconds(5));
ownerClock = 100;
ownerReader.Text = "We should leave.";
await ownerPipeline.ProcessAsync(tinyFrame, fullRegion);
await ownerPipeline.WaitForTranslationsAsync().WaitAsync(TimeSpan.FromSeconds(5));
ownerClock = 200;
ownerReader.Text = "Hello there.";
await ownerPipeline.ProcessAsync(tinyFrame, fullRegion);
await ownerPipeline.WaitForTranslationsAsync().WaitAsync(TimeSpan.FromSeconds(5));
Check(ownerTranslator.Sources.SequenceEqual(new[] { "Hello there.", "We should leave.", "Hello there." }),
    "Intervening source forces new translation, not old recall");
Check(displays.Count(x => x.Text is not null) == 3 &&
    displays.Where(x => x.Text is null).Count() == 2 &&
    displays.Take(displays.Count - 1).All(x => !ownerPipeline.IsCurrentLiveDisplay(x.Version)),
    "Exactly one version owns the UI");
ownerPipeline.Reset();
Check(displays.Last().Text is null && ownerPipeline.IsCurrentLiveDisplay(displays.Last().Version), "Reset sends authoritative clear");

// Cached blanks cannot independently prove disappearance. The pending
// absence requests a fresh OCR observation through the existing scheduler.
long blankClock = 0;
var blankStable = new SubtitleStabilizer(clock: () => blankClock) { AdaptiveProgressiveText = true };
Check(blankStable.Feed("Hello there.").Kind == StabilizerKind.Translate, "Initial visible source");
blankClock = 100;
Check(blankStable.Feed("").Kind == StabilizerKind.None && blankStable.HasPendingCandidate, "Fresh blank requests confirmation");
blankClock = 100 + SubtitleStabilizer.ClearAfterMs;
Check(blankStable.Feed("", freshObservation: false).Kind == StabilizerKind.None, "Cached blank cannot clear");
Check(blankStable.Feed("").Kind == StabilizerKind.Clear, "Independently observed absence clears");

// Exact immediate dropout restoration must not translate or commit context
// again, but receives a fresh owner/display version.
ownerClock = 1000;
ownerReader.Text = "Hello there.";
await ownerPipeline.ProcessAsync(tinyFrame, fullRegion);
await ownerPipeline.WaitForTranslationsAsync().WaitAsync(TimeSpan.FromSeconds(5));
int beforeDropout = ownerTranslator.Sources.Count;
ownerClock = 1100;
ownerReader.Text = "";
await ownerPipeline.ProcessAsync(tinyFrame, fullRegion);
ownerClock = 2000;
await ownerPipeline.ProcessAsync(tinyFrame, fullRegion);
Check(displays.Last().Text is null, "Confirmed disappearance clears UI");
ownerClock = 2100;
ownerReader.Text = "Hello there.";
await ownerPipeline.ProcessAsync(tinyFrame, fullRegion);
await ownerPipeline.WaitForTranslationsAsync().WaitAsync(TimeSpan.FromSeconds(5));
Check(ownerTranslator.Sources.Count == beforeDropout && displays.Last().Text is not null, "Immediate exact restoration uses accepted result");

// Context is metadata, not old words concatenated into today's target.
var contextInner = new ContextAuditTranslator();
var contextWrapper = new ContinuationTranslator(contextInner) { CombineAdjacentDialogue = false };
contextWrapper.EnableDisplayedOnlyContext();
var firstContextResult = await contextWrapper.TranslateAsync("We need to");
contextWrapper.CommitAcceptedSubtitle("We need to", firstContextResult);
var nextContextResult = await contextWrapper.TranslateAsync("find the key.");
contextWrapper.CommitAcceptedSubtitle("find the key.", nextContextResult);
Check(contextInner.Inputs.SequenceEqual(new[] { "We need to", "find the key." }), "Current target excludes previous dialogue");
Check(contextInner.Accepted.SequenceEqual(contextInner.Inputs), "Only explicit acceptance updates context");
contextWrapper.ResetAcceptedContext();
Check(contextInner.Accepted.Count == 0 && contextInner.Resets == 1, "Session reset clears inner context");
contextInner.BlockNext = true;
var oldContextWork = contextWrapper.TranslateAsync("Old scene.");
await contextInner.Started.Task.WaitAsync(TimeSpan.FromSeconds(5));
contextWrapper.ResetAcceptedContext();
contextInner.Release.TrySetResult("مشهد قديم");
var oldContextResult = await oldContextWork.WaitAsync(TimeSpan.FromSeconds(5));
contextWrapper.CommitAcceptedSubtitle("Old scene.", oldContextResult);
Check(contextInner.Accepted.Count == 0, "Late response cannot stage context after reset");

// Shared native admission: one active lease, dialogue ahead of already
// waiting side work, FIFO within the same class and immediate cancellation.
var admission = new InferenceAdmissionGate();
var activeAdmission = await admission.EnterAsync(InferenceWorkKind.LiveZone);
using var canceledWait = new CancellationTokenSource();
var zoneAdmission = admission.EnterAsync(InferenceWorkKind.LiveZone);
var manualAdmission = admission.EnterAsync(InferenceWorkKind.Manual);
var canceledAdmission = admission.EnterAsync(InferenceWorkKind.LiveDialogue, canceledWait.Token);
var liveAdmission1 = admission.EnterAsync(InferenceWorkKind.LiveDialogue);
var liveAdmission2 = admission.EnterAsync(InferenceWorkKind.LiveDialogue);
Check(admission.WaitingCount == 5 && !liveAdmission1.IsCompleted, "No concurrent native admission");
canceledWait.Cancel();
try { await canceledAdmission; throw new Exception("Canceled admission was granted"); }
catch (OperationCanceledException) { }
Check(admission.WaitingCount == 4, "Obsolete waiter removed immediately");
activeAdmission.Dispose();
var liveLease1 = await liveAdmission1.WaitAsync(TimeSpan.FromSeconds(5));
Check(!liveAdmission2.IsCompleted && !manualAdmission.IsCompleted && !zoneAdmission.IsCompleted, "Dialogue wins over queued manual and zone");
liveLease1.Dispose();
liveLease1.Dispose(); // lease is idempotent
var liveLease2 = await liveAdmission2.WaitAsync(TimeSpan.FromSeconds(5));
Check(!manualAdmission.IsCompleted, "FIFO within live class");
liveLease2.Dispose();
var manualLease = await manualAdmission.WaitAsync(TimeSpan.FromSeconds(5));
Check(!zoneAdmission.IsCompleted, "Manual wins over automatic zones");
manualLease.Dispose();
(await zoneAdmission.WaitAsync(TimeSpan.FromSeconds(5))).Dispose();
Check(admission.WaitingCount == 0, "Queue drains");
using (var finalLease = await admission.EnterAsync(InferenceWorkKind.Initialization))
    Check(admission.WaitingCount == 0, "Gate reusable after cancellation");
for (int iteration = 0; iteration < 50; iteration++)
{
    var heldLease = await admission.EnterAsync(InferenceWorkKind.Manual);
    using var raceCancellation = new CancellationTokenSource();
    var racing = admission.EnterAsync(InferenceWorkKind.LiveDialogue, raceCancellation.Token);
    await Task.WhenAll(Task.Run(heldLease.Dispose), Task.Run(raceCancellation.Cancel));
    try { (await racing.WaitAsync(TimeSpan.FromSeconds(5))).Dispose(); }
    catch (OperationCanceledException) { }
    using var recoveredAdmission = await admission.EnterAsync(InferenceWorkKind.Manual).WaitAsync(TimeSpan.FromSeconds(5));
    Check(admission.WaitingCount == 0, "Grant/cancellation race cannot leak lease");
}

// A completed response between the first conflicting fresh OCR reading
// and confirmation must not flash on screen. If the first reading was an
// OCR miss, publish the already completed result after recovery.
foreach (var recoverSource in new[] { true, false })
{
    long uncertainClock = 0;
    var uncertainReader = new AuditReader { Text = "Hello there." };
    var uncertainSender = new AuditSender();
    var uncertainTranslator = new SpeculationAuditTranslator();
    var uncertainPipeline = new SubtitlePipeline(uncertainReader, uncertainTranslator, uncertainSender,
        clock: () => uncertainClock, synchronizeWithVisibleText: true)
    {
        AdaptiveProgressiveText = true, RequireFreshOcrConfirmation = true, PreferCurrentSubtitle = true
    };
    await uncertainPipeline.ProcessAsync(tinyFrame, fullRegion);
    await uncertainTranslator.Started.Task.WaitAsync(TimeSpan.FromSeconds(5));
    uncertainClock = 100;
    uncertainReader.Text = "We should leave";
    await uncertainPipeline.ProcessAsync(tinyFrame, fullRegion);
    uncertainTranslator.Release.TrySetResult("أهلا");
    await uncertainPipeline.WaitForTranslationsAsync().WaitAsync(TimeSpan.FromSeconds(5));
    Check(uncertainSender.Sent == 0, "Result during uncertain source cannot flash on display");
    uncertainClock = 200;
    uncertainReader.Text = recoverSource ? "Hello there." : "We should leave";
    await uncertainPipeline.ProcessAsync(tinyFrame, fullRegion);
    if (recoverSource)
        Check(uncertainSender.Sent == 1 && uncertainTranslator.Sources.Count == 1, "OCR recovery publishes completed result once");
    else
    {
        Check(uncertainSender.Sent == 0, "Retirement discards completed uncertain result");
        uncertainClock = 380;
        await uncertainPipeline.ProcessAsync(tinyFrame, fullRegion);
        await uncertainPipeline.WaitForTranslationsAsync().WaitAsync(TimeSpan.FromSeconds(5));
        Check(uncertainSender.Sent == 1 && uncertainPipeline.LastPair?.Source == "We should leave", "Only confirmed new source displayed");
    }
}
var shortSpeech = new SubtitleStabilizer { AdaptiveProgressiveText = true };
Check(shortSpeech.Feed("No.").Kind == StabilizerKind.Translate, "Two-letter spoken subtitle is not blank");
Check(shortSpeech.Feed("Ok!").Kind == StabilizerKind.Translate, "Short spoken reply is not blank");
Check(shortSpeech.Feed("X").Kind == StabilizerKind.None, "Isolated noise still treated as empty");

// Clean unpunctuated conflicts cannot be suppressed forever as a fuzzy
// reread. They still need independent evidence and the existing quiet rule.
long nearClock = 0;
var nearStable = new SubtitleStabilizer(clock: () => nearClock) { AdaptiveProgressiveText = true };
nearStable.Feed("I can stay here");
nearClock = SubtitleStabilizer.UnfinishedQuietMs;
Check(nearStable.Feed("I can stay here").Kind == StabilizerKind.Translate, "Initial unpunctuated caption");
nearClock += 100;
Check(nearStable.Feed("I can't stay here").Kind == StabilizerKind.None && nearStable.HasPendingCandidate, "Unpunctuated conflict pending");
nearClock += SubtitleStabilizer.UnfinishedQuietMs;
Check(nearStable.Feed("I can't stay here").Kind == StabilizerKind.Translate, "Confirmed unpunctuated negation not swallowed");
nearStable.Reset();
nearStable.Feed("It's the remote to my dad's TV.");
Check(nearStable.Feed("It's the remote to my dad's T").Kind == StabilizerKind.None && !nearStable.HasPendingCandidate, "Ignored clipped read does not indefinitely hold completed result");
Check(LiveDialogueQuality.IsRecoverable("We should keep a look-out", word => word is "We" or "should" or "keep" or "a", allowUnpunctuated: true), "Readable unpunctuated dialogue can survive spellcheck");
Check(!LiveDialogueQuality.IsRecoverable("We should keep a look-out", word => word is "We" or "should" or "keep" or "a"), "Legacy punctuation gate preserved");

// Production recording regressions: fragmented glyphs and clipped interiors.
Check(LiveDialogueQuality.IsSeverelyCorrupt("C an h e [D?"), "Fragmented pink OCR rejected");
Check(LiveDialogueQuality.IsSeverelyCorrupt("62 d r-ne.", word => false), "Fragmented OCR noise rejected");
Check(LiveDialogueQuality.IsSeverelyCorrupt("Exir", word => word == "Exit"), "Unknown isolated OCR token rejected");
Check(!LiveDialogueQuality.IsSeverelyCorrupt("Can I help?", word => true), "Valid short dialogue accepted");
Check(!LiveDialogueQuality.IsSeverelyCorrupt("No.", word => false), "Short spoken reply accepted");
long clippedClock = 0;
var clippedStable = new SubtitleStabilizer(clock: () => clippedClock) { AdaptiveProgressiveText = true };
Check(clippedStable.Feed("Plus he knew how to make it look cool. Like you, with your hat.").Kind == StabilizerKind.Translate, "Full caption accepted");
clippedClock += 100;
Check(clippedStable.Feed("knew how to make it look cool. Like you, with your").Kind == StabilizerKind.None, "Interior clipping ignored");
clippedClock += SubtitleStabilizer.UnfinishedQuietMs;
Check(clippedStable.Feed("knew how to make it look cool. Like you, with your").Kind == StabilizerKind.None && !clippedStable.HasPendingCandidate, "Repeated clipped interior does not replace full caption");
var pinkFixture = new Frame(new byte[] { 214, 181, 218, 255, 240, 240, 240, 255, 80, 110, 100, 255 }, 3, 1, 12);
var pinkMask = TextImage.PinkTextOnly(pinkFixture);
Check(pinkMask is not null && pinkMask.Pixels[0] == 0 && pinkMask.Pixels[4] == 255 && pinkMask.Pixels[8] == 255, "Pink ink isolated without neutral/green pixels");
Check(TextImage.PinkTextOnly(new Frame(new byte[] { 240, 240, 240, 255 }, 1, 1, 4)) is null, "No pink ink in neutral image");

var damagedReader = new AuditReader { Text = "C an h e [D?" };
var damagedTranslator = new RecordingAuditTranslator();
var damagedSender = new AuditSender();
var damagedPipeline = new SubtitlePipeline(damagedReader, damagedTranslator, damagedSender, synchronizeWithVisibleText: true)
{
    AdaptiveProgressiveText = true, RequireFreshOcrConfirmation = true, PreferCurrentSubtitle = true
};
await damagedPipeline.ProcessAsync(tinyFrame, fullRegion);
await damagedPipeline.WaitForTranslationsAsync().WaitAsync(TimeSpan.FromSeconds(5));
Check(damagedTranslator.Sources.Count == 0, "Unreadable OCR never enters translation");
damagedReader.Text = "Can I help?";
await damagedPipeline.ProcessAsync(tinyFrame, fullRegion);
await damagedPipeline.WaitForTranslationsAsync().WaitAsync(TimeSpan.FromSeconds(5));
Check(damagedTranslator.Sources.SequenceEqual(new[] { "Can I help?" }), "Corrected OCR is still eligible for translation");

// Replay the full-sentence growth pattern observed at 01:08:49–54.
// A completed sentence remains visible as a valid prefix of later dialogue;
// the next owner replaces it atomically, without hide/show flicker.
long growingClock = 0;
var growingReader = new AuditReader { Text = "Nah, he was ok." };
var growingSender = new AuditSender();
var growingTranslator = new RecordingAuditTranslator();
var growingPipeline = new SubtitlePipeline(growingReader, growingTranslator, growingSender,
    clock: () => growingClock, synchronizeWithVisibleText: true)
{
    AdaptiveProgressiveText = true, RequireFreshOcrConfirmation = true, PreferCurrentSubtitle = true
};
await growingPipeline.ProcessAsync(tinyFrame, fullRegion);
await growingPipeline.WaitForTranslationsAsync().WaitAsync(TimeSpan.FromSeconds(5));
Check(growingSender.Sent == 1, "Initial complete sentence displayed");
growingClock = 100;
growingReader.Text = "Nah, he was ok. I actually saw him";
await growingPipeline.ProcessAsync(tinyFrame, fullRegion);
growingClock = 200;
await growingPipeline.ProcessAsync(tinyFrame, fullRegion);
Check(growingSender.Cleared == 0 && growingSender.Sent == 1, "Growing continuation does not retire displayed complete prefix");
growingClock = 250;
growingReader.Text = "Nah, he was ok. I actually saw him whoop shoplifters with it.";
await growingPipeline.ProcessAsync(tinyFrame, fullRegion);
await growingPipeline.WaitForTranslationsAsync().WaitAsync(TimeSpan.FromSeconds(5));
Check(growingSender.Cleared == 0 && growingSender.Sent == 2 &&
    growingTranslator.Sources.Last() == growingReader.Text, "Completed continuation replaces without intermediate clear");
growingClock = 500;
growingReader.Text = "My dad gave it to me.";
await growingPipeline.ProcessAsync(tinyFrame, fullRegion);
await growingPipeline.WaitForTranslationsAsync().WaitAsync(TimeSpan.FromSeconds(5));
Check(growingSender.Cleared == 1 && growingSender.Sent == 3, "Different dialogue retires prior display");
Check(!TextMatch.ContainsCompletedPrefix("I can stay here.", "I can"), "Unfinished prefix is not safe to carry");
Check(!TextMatch.ContainsCompletedPrefix("I can't stay here.", "I can."), "Negation is not a completed prefix");

// A failed inference on a carried display must revoke it; a blank after
// ForgetSent cannot otherwise identify that it still owns a visible result.
var failingReader = new AuditReader { Text = "Nah, he was ok." };
var failingSender = new AuditSender();
var failingTranslator = new FailSecondAuditTranslator();
var failingPipeline = new SubtitlePipeline(failingReader, failingTranslator, failingSender,
    synchronizeWithVisibleText: true) { AdaptiveProgressiveText = true, RequireFreshOcrConfirmation = true };
await failingPipeline.ProcessAsync(tinyFrame, fullRegion);
await failingPipeline.WaitForTranslationsAsync().WaitAsync(TimeSpan.FromSeconds(5));
failingReader.Text = "Nah, he was ok. I actually saw him whoop shoplifters with it.";
await failingPipeline.ProcessAsync(tinyFrame, fullRegion);
await failingPipeline.WaitForTranslationsAsync().WaitAsync(TimeSpan.FromSeconds(5));
Check(failingSender.Sent == 1 && failingSender.Cleared == 1, "Failed replacement retires carried display");

// Benchmark metrics must expose deletion, insertion, negation and punctuation.
Check(BenchmarkText.EditDistance("Hello there.", " HELLO\nthere. ") == 0, "Layout/case normalization");
Check(BenchmarkText.EditDistance("Can I help?", "") == 11, "Missing subtitle counts all characters");
Check(BenchmarkText.EditDistance("", "noise") == 5, "Blank false positive measured");
Check(BenchmarkText.EditDistance("I can stay.", "I can't stay.") == 2, "Meaning-changing edit measured");
Check(BenchmarkText.EditDistance("No!", "No?") == 1, "Punctuation retained");

// Benchmark-only recovery policy: valid words are not proof that the
// OCR saw the whole caption. Never replace a clean read with unrelated text.
var incompleteFast = new AuditReader { Text = "Was he" };
var incompleteStrong = new AuditReader { Text = "Was he sick?" };
var recoveryTrial = new HybridReader(incompleteFast, incompleteStrong)
{
    RequireFreshEvidence = true, ProbeIncompleteDialogue = true
};
Check(recoveryTrial.ReadLines(tinyFrame, false).Text == "Was he sick?", "Independent same-frame completion");
incompleteFast.Text = "C\\nI help?".Replace("\\n", "\n");
incompleteStrong.Text = "Can I help?";
Check(recoveryTrial.ReadLines(tinyFrame, false).Text == "Can I help?", "Detached leading glyph repaired by second reader");
incompleteFast.Text = "Was he";
incompleteStrong.Text = "Did he leave?";
Check(recoveryTrial.ReadLines(tinyFrame, false).Text == "Was he", "Unrelated plausible text is not completion");
incompleteFast.Text = "No.";
incompleteStrong.Text = "No. I won't.";
var beforeShort = recoveryTrial.StrongRuns;
Check(recoveryTrial.ReadLines(tinyFrame, false).Text == "No." && recoveryTrial.StrongRuns == beforeShort,
    "Valid short complete utterance does not force costly recovery");
var existingHybrid = new HybridReader(new AuditReader { Text = "Was he" }, new AuditReader { Text = "Was he sick?" })
    { RequireFreshEvidence = true };
Check(existingHybrid.ReadLines(tinyFrame, false).Text == "Was he", "Production recovery policy remains opt-in");

Console.WriteLine("Nano, OCR scheduler, stabilization, pixel equivalence, pipeline, persistence, SSE, snapshot writer, manual cancellation, locator, OCR ownership, queue and recall smoke checks passed.");

sealed class AuditReader : ITextReader
{
    public string Text { get; set; } = "";
    public string Read(Frame image) => Text;
}

sealed class AuditSender : ISubtitleSender
{
    public int Sent { get; private set; }
    public void SendSubtitle(string text, int durationMs = 15000, TextBox? box = null, bool paragraphs = false, bool replaces = false) => Sent++;
    public int Cleared { get; private set; }
    public void Clear() => Cleared++;
}

sealed class AuditTranslator : ITextTranslator
{
    public TaskCompletionSource<bool> Started { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
    public TaskCompletionSource<string> Result { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
    public Task<string> TranslateAsync(string text, CancellationToken cancellationToken = default)
    {
        Started.TrySetResult(true);
        // Deliberately ignores cancellation to simulate a slow native/cloud backend.
        return Result.Task;
    }
}


sealed class CountingReader(Action count) : ITextReader
{
    public string Read(Frame image) { count(); return ""; }
}

sealed class FlakyAuditReader : ITextReader
{
    public bool Fail { get; set; }
    public int Reads { get; private set; }
    public string Read(Frame image)
    {
        Reads++;
        if (Fail) throw new InvalidOperationException("Test OCR failure");
        return "Hello there.";
    }
}

sealed class BlockingAuditReader : ITextReader
{
    public int Reads { get; private set; }
    public TaskCompletionSource<bool> Started { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
    public TaskCompletionSource<bool> Release { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
    public string Read(Frame image)
    {
        Reads++;
        Started.TrySetResult(true);
        Release.Task.WaitAsync(TimeSpan.FromSeconds(5)).GetAwaiter().GetResult();
        return "Hello there.";
    }
}

sealed class AuditModelTransport(byte[] bytes) : HttpMessageHandler
{
    protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
        Task.FromResult(new HttpResponseMessage(System.Net.HttpStatusCode.OK) { Content = new ByteArrayContent(bytes), RequestMessage = request });
}

sealed class RecordingAuditTranslator : ITextTranslator
{
    public List<string> Sources { get; } = [];
    public Task<string> TranslateAsync(string text, CancellationToken cancellationToken = default)
    {
        Sources.Add(text);
        return Task.FromResult("دي الريموت بتاع التلفزيون بتاع بابا");
    }
}

sealed class SpeculationAuditTranslator : ITextTranslator
{
    public System.Collections.Concurrent.ConcurrentQueue<string> Sources { get; } = new();
    public TaskCompletionSource<bool> Started { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
    public TaskCompletionSource<string> Release { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
    public CancellationToken FirstToken { get; private set; }
    public Task<string> TranslateAsync(string text, CancellationToken cancellationToken = default)
    {
        Sources.Enqueue(text);
        if (Sources.Count == 1)
        {
            FirstToken = cancellationToken;
            Started.TrySetResult(true);
            return Release.Task;
        }
        return Task.FromResult("خليك قريب مني لحد وقتها، ماشي؟");
    }
}

sealed class ContextAuditTranslator : ITextTranslator, IDeferredDialogueTranslator
{
    public List<string> Inputs { get; } = [];
    public List<string> Accepted { get; } = [];
    public int Resets { get; private set; }
    public bool BlockNext { get; set; }
    public TaskCompletionSource<bool> Started { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
    public TaskCompletionSource<string> Release { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
    public Task<string> TranslateAsync(string text, CancellationToken cancellationToken = default)
    {
        Inputs.Add(text);
        if (!BlockNext) return Task.FromResult("ترجمة");
        BlockNext = false;
        Started.TrySetResult(true);
        return Release.Task;
    }
    public void EnableDisplayedOnlyContext() { }
    public void CommitAcceptedDialogue(string text, string translation, string? speaker) => Accepted.Add(text);
    public void ResetDialogueContext() { Resets++; Accepted.Clear(); }
}

sealed class FailSecondAuditTranslator : ITextTranslator
{
    private int calls;
    public Task<string> TranslateAsync(string text, CancellationToken cancellationToken = default) =>
        ++calls == 1 ? Task.FromResult("لأ، كان كويس") :
        Task.FromException<string>(new TranslatorException(TranslatorStatus.EngineFailed));
}
