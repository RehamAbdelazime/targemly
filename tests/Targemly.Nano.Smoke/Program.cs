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
Console.WriteLine("Nano prompt/response smoke checks passed.");
