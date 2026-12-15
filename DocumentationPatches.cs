#nullable enable

using System;
using System.Collections.Generic;
using System.Text.RegularExpressions;
using System.Threading.Tasks;
using HarmonyLib;
using Lua;

namespace LuaRoutineExtensions;

[HarmonyPatch(typeof(LuaEntity), nameof(LuaEntity.GetDocumentation))]
internal static class RoutineDocumentationPatch
{
    private static void Postfix(ref string __result)
    {
        __result = RoutineDocumentation.Enrich(__result);
    }
}

[HarmonyPatch(typeof(InferenceServerSetupHandler), nameof(InferenceServerSetupHandler.GenerateSimpleLowTemp))]
internal static class RoutineGenerationPromptPatch
{
    private static void Prefix(ref List<string> dialog, out bool __state)
    {
        var corrected = RoutineDocumentation.CorrectGenerationDialog(dialog);
        __state = dialog.Count == 1 && !ReferenceEquals(dialog, corrected);
        dialog = corrected;
    }

    private static void Postfix(bool __state, ref Task<string> __result)
    {
        if (__state)
            __result = ValidateGenerationAsync(__result);
    }

    private static async Task<string> ValidateGenerationAsync(Task<string> generation)
    {
        string response = await generation;
        // Like Silverpine, strip the closing fence. Some backends also echo
        // the opening Lua fence from the supplied prefill.
        string script = response.Trim().TrimEnd('`').Trim();
        const string selector = "GetTargetRoutineID";
        var header = Regex.Match(script,
            @"\A(?:```(?:lua)?[ \t]*\r?\n\s*)?function\s+([a-zA-Z_][a-zA-Z_0-9]*)\s*\(");
        string name = header.Groups[1].Value;
        // Stock checks only StartsWith, so a pluralized name can silently
        // leave the previous selector installed in the NPC's Lua state.
        if (!name.Equals(selector, StringComparison.OrdinalIgnoreCase) &&
            !name.Equals(selector + "s", StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException(
                "Generated routine must begin with function GetTargetRoutineID(hour).");

        if (name != selector || !script.StartsWith("function " + selector, StringComparison.Ordinal))
            script = "function " + selector + script.Substring(header.Groups[1].Index + name.Length);
        // Compile in isolation. Never run model output or call world APIs here.
        using var state = LuaState.Create();
        state.Load(script.AsSpan(), "generated NPC routine");
        return script;
    }
}
