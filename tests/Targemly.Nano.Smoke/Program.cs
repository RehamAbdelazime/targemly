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
    """{"choices":[{"finish_reason":"stop","message":{"content":"<think>أنا خلصت."}}]}"""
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
var pendingScheduler = new ReadScheduler(maxReuse: 4, maxReuseMs: 550, clock: () => now, maxPendingReuseMs: 120);
pendingScheduler.Plan([0]);
pendingScheduler.Record("I need a minute");
now += 119;
Check(pendingScheduler.Plan([0], pendingConfirmation: true).Reuse, "Pending budget not reached");
now++;
Check(!pendingScheduler.Plan([0], pendingConfirmation: true).Reuse, "Pending source receives fresh OCR");
Console.WriteLine("Nano prompt/response, OCR scheduler and stabilization smoke checks passed.");
