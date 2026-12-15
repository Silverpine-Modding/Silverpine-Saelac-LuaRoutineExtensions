#nullable enable

using BepInEx;
using BepInEx.Logging;
using HarmonyLib;
using Lua;
using System;
using System.Collections.Generic;
using System.Reflection;
using System.Threading;
using System.Threading.Tasks;
using UnityEngine;

namespace LuaRoutineExtensions;

[BepInPlugin(PluginGuid, PluginName, PluginVersion)]
public sealed class Plugin : BaseUnityPlugin
{
    public const string PluginGuid =
        "renegadex.silverpine.luaroutineextensions";
    public const string PluginName = "Lua Routine Extensions";
    public const string PluginVersion = "1.1.2";

    private static readonly FieldInfo? LuaAccessibleFunctionsField =
        typeof(LuaEntity).GetField(
            "luaAccessibleFunctions",
            BindingFlags.NonPublic | BindingFlags.Static);

    private static readonly Dictionary<string, CurrentEvent> EventsByName = IndexEnumNames<CurrentEvent>();
    private static readonly Dictionary<string, NPCName> NpcsByName = IndexEnumNames<NPCName>();
    private const int MaxDistinctWarnings = 64;
    private static readonly object WarningLock = new();
    private static readonly HashSet<(string Category, string Value)> EmittedWarnings = new();
    private static readonly string EventNames = string.Join(", ", Enum.GetNames(typeof(CurrentEvent)));

    private static ManualLogSource Log = null!;

    private void Awake()
    {
        Log = Logger;

        // Silverpine destroys bootstrap hosts. Patches remain for the process,
        // and a changed inference or editor API must not disable runtime support.
        InstallPatch(typeof(WeekdayCompatibilityPatch));
        InstallPatch(typeof(RoutineDocumentationPatch));
        InstallPatch(typeof(RoutineGenerationPromptPatch));

        if (LuaAccessibleFunctionsField?.GetValue(null)
            is not List<LuaAccessibleFunction> registry)
        {
            Logger.LogError(
                "Could not access LuaEntity.luaAccessibleFunctions. " +
                "No Lua routine functions were registered.");
            return;
        }

        int registered = 0;
        foreach (LuaAccessibleFunction function in CreateFunctions())
        {
            if (ContainsFunction(
                    registry,
                    function.tableName,
                    function.luaFunction.Name))
            {
                Logger.LogWarning(
                    $"Skipped existing Lua function " +
                    $"{function.tableName}.{function.luaFunction.Name}.");
                continue;
            }

            registry.Add(function);
            registered++;
        }

        Logger.LogInfo(
            $"Registered {registered} custom-character Lua routine " +
            "functions.");
    }

    private void InstallPatch(Type patch)
    {
        try
        {
            Harmony.CreateAndPatchAll(patch, PluginGuid);
            Logger.LogInfo($"Installed {patch.Name}.");
        }
        catch (Exception exception)
        {
            Logger.LogError($"Could not install {patch.Name}: {exception}");
        }
    }

    internal static IEnumerable<LuaAccessibleFunction> CreateFunctions()
    {
        string eventNames = "eventName is a quoted, case-insensitive string: " + EventNames + ".";

        yield return new LuaAccessibleFunction(
            "Events",
            new LuaFunction("IsActive", IsEventActive),
            "IsActive(eventName)",
            eventNames,
            RoutineDocumentation.EventActivity);

        yield return new LuaAccessibleFunction(
            "Events",
            new LuaFunction("GetDaysUntil", GetDaysUntilEvent),
            "GetDaysUntil(eventName)",
            eventNames,
            RoutineDocumentation.EventDays);

        yield return new LuaAccessibleFunction(
            "NPC",
            new LuaFunction("IsVendorActive", IsVendorActive),
            "IsVendorActive(npcName)",
            RoutineDocumentation.NpcNameInput,
            RoutineDocumentation.VendorActivity);

        yield return new LuaAccessibleFunction(
            "NPC",
            new LuaFunction(
                "IsBaseRoutineActivity",
                IsBaseRoutineActivity),
            "IsBaseRoutineActivity(npcName, activity)",
            RoutineDocumentation.NpcNameInput + " activity is a quoted, " +
            "case-sensitive internal activity string supplied by the author.",
            RoutineDocumentation.BaseRoutineActivity);

        yield return new LuaAccessibleFunction(
            "NPC",
            new LuaFunction("HasGivenKeys", HasGivenKeys),
            "HasGivenKeys(npcName)",
            RoutineDocumentation.NpcNameInput,
            RoutineDocumentation.GivenKeys);

        yield return new LuaAccessibleFunction(
            "NPC",
            new LuaFunction("IsWithinDistance", IsWithinDistance),
            "IsWithinDistance(firstNpcName, secondNpcName, maximumDistance)",
            "The first two inputs follow npcName rules above. " +
            "maximumDistance is a finite, non-negative number of world tiles.",
            RoutineDocumentation.WithinDistance);
    }

    private static bool ContainsFunction(
        IEnumerable<LuaAccessibleFunction> registry,
        string tableName,
        string functionName)
    {
        foreach (LuaAccessibleFunction existing in registry)
        {
            if (string.Equals(
                    existing.tableName,
                    tableName,
                    StringComparison.Ordinal)
                && string.Equals(
                    existing.luaFunction.Name,
                    functionName,
                    StringComparison.Ordinal))
            {
                return true;
            }
        }

        return false;
    }

    private static ValueTask<int> IsEventActive(
        LuaFunctionExecutionContext context,
        CancellationToken cancellationToken)
    {
        _ = cancellationToken;
        if (!TryArgument(context, 0, "Events.IsActive", out string eventName))
            return new ValueTask<int>(context.Return(false));
        bool result = false;

        try
        {
            var events = CurrentEventsSystem.Instance;
            if (TryParseEvent(eventName, out CurrentEvent currentEvent) && events != null)
            {
                // Mirror 1.7.3 GetActiveEvents without building the entire list.
                // Only Mirel needs a loaded NPC, and Orson takes precedence.
                result = DaysUntil(events, currentEvent) == 0 &&
                    (currentEvent != CurrentEvent.MirelAtTavern ||
                     events.GetDaysUntilEvent(CurrentEvent.OrsonAtTavern) != 0);
            }
        }
        catch (Exception exception)
        {
            WarnOnce(
                $"event-active:{eventName}",
                $"Events.IsActive(\"{eventName}\") failed: " +
                exception.Message);
        }

        return new ValueTask<int>(context.Return(result));
    }

    private static ValueTask<int> GetDaysUntilEvent(
        LuaFunctionExecutionContext context,
        CancellationToken cancellationToken)
    {
        _ = cancellationToken;
        if (!TryArgument(context, 0, "Events.GetDaysUntil", out string eventName))
            return new ValueTask<int>(context.Return(-1d));
        double result = -1d;

        try
        {
            var events = CurrentEventsSystem.Instance;
            if (TryParseEvent(eventName, out CurrentEvent currentEvent) && events != null)
                result = DaysUntil(events, currentEvent);
        }
        catch (Exception exception)
        {
            WarnOnce(
                $"event-days:{eventName}",
                $"Events.GetDaysUntil(\"{eventName}\") failed: " +
                exception.Message);
        }

        return new ValueTask<int>(context.Return(result));
    }

    private static ValueTask<int> IsVendorActive(
        LuaFunctionExecutionContext context,
        CancellationToken cancellationToken)
    {
        _ = cancellationToken;
        if (!TryArgument(context, 0, "NPC.IsVendorActive", out string npcName))
            return new ValueTask<int>(context.Return(false));
        bool result = false;

        try
        {
            if (TryResolveNpc(npcName, out NeuralNPC npc))
                result = npc.IsVendorActive();
        }
        catch (Exception exception)
        {
            WarnNpcQueryFailure("vendor", npcName, exception);
        }

        return new ValueTask<int>(context.Return(result));
    }

    private static ValueTask<int> IsBaseRoutineActivity(
        LuaFunctionExecutionContext context,
        CancellationToken cancellationToken)
    {
        _ = cancellationToken;
        const string query = "NPC.IsBaseRoutineActivity";
        if (!TryArgument(context, 0, query, out string npcName) ||
            !TryArgument(context, 1, query, out string activity))
            return new ValueTask<int>(context.Return(false));
        bool result = false;

        try
        {
            if (TryResolveNpc(npcName, out NeuralNPC npc)
                && npc.TryGetComponent(out NPCRoutineExecutor executor))
            {
                result = executor.IsBaseRoutineActivitySpecified(activity);
            }
        }
        catch (Exception exception)
        {
            WarnNpcQueryFailure("base-routine", npcName, exception);
        }

        return new ValueTask<int>(context.Return(result));
    }

    private static ValueTask<int> HasGivenKeys(
        LuaFunctionExecutionContext context,
        CancellationToken cancellationToken)
    {
        _ = cancellationToken;
        if (!TryArgument(context, 0, "NPC.HasGivenKeys", out string npcName))
            return new ValueTask<int>(context.Return(false));
        bool result = false;

        try
        {
            if (TryResolveNpc(npcName, out NeuralNPC npc))
                result = npc.givenKeys;
        }
        catch (Exception exception)
        {
            WarnNpcQueryFailure("keys", npcName, exception);
        }

        return new ValueTask<int>(context.Return(result));
    }

    private static ValueTask<int> IsWithinDistance(
        LuaFunctionExecutionContext context,
        CancellationToken cancellationToken)
    {
        _ = cancellationToken;
        const string query = "NPC.IsWithinDistance";
        if (!TryArgument(context, 0, query, out string firstNpcName) ||
            !TryArgument(context, 1, query, out string secondNpcName) ||
            !TryArgument(context, 2, query, out double maximumDistance))
            return new ValueTask<int>(context.Return(false));
        bool result = false;

        try
        {
            if (double.IsNaN(maximumDistance)
                || double.IsInfinity(maximumDistance)
                || maximumDistance < 0d)
            {
                WarnOnce(
                    "distance-value",
                    "NPC.IsWithinDistance requires a finite, " +
                    "non-negative maximumDistance.");
            }
            else if (TryResolveNpc(firstNpcName, out NeuralNPC firstNpc)
                && TryResolveNpc(secondNpcName, out NeuralNPC secondNpc))
            {
                result = WithinTileDistance(
                    firstNpc.transform.GetVector2IntPosition(),
                    secondNpc.transform.GetVector2IntPosition(),
                    maximumDistance);
            }
        }
        catch (Exception exception)
        {
            WarnOnce(
                $"distance:{firstNpcName}:{secondNpcName}",
                $"NPC.IsWithinDistance(\"{firstNpcName}\", " +
                $"\"{secondNpcName}\", ...) failed: {exception.Message}");
        }

        return new ValueTask<int>(context.Return(result));
    }

    private static bool TryArgument<T>(
        in LuaFunctionExecutionContext context, int index, string query, out T value)
    {
        if (index < context.ArgumentCount && context.Arguments[index].TryRead<T>(out value!))
            return true;

        if (ReserveWarning("invalid-argument", query, out bool last))
        {
            string expected = typeof(T) == typeof(string) ? "string" : "number";
            WriteWarning($"{query} expects a {expected} at argument {index + 1}.", last);
        }
        value = default!;
        return false;
    }

    private static bool WithinTileDistance(Vector2Int first, Vector2Int second, double maximum)
    {
        // Match Lua's double precision even at an exact diagonal boundary.
        double dx = (double)first.x - second.x;
        double dy = (double)first.y - second.y;
        return Math.Sqrt(dx * dx + dy * dy) <= maximum;
    }

    private static Dictionary<string, T> IndexEnumNames<T>() where T : struct, Enum
    {
        var result = new Dictionary<string, T>(StringComparer.OrdinalIgnoreCase);
        foreach (string name in Enum.GetNames(typeof(T)))
            result.Add(name, (T)Enum.Parse(typeof(T), name));
        return result;
    }

    private static int DaysUntil(CurrentEventsSystem events, CurrentEvent currentEvent)
    {
        if (WorldInfoManager.Instance == null)
            return -1;
        if (currentEvent == CurrentEvent.MirelAtTavern &&
            (NeuralNPC.neuralNPCs == null ||
             !NeuralNPC.neuralNPCs.TryGetValue(NPCName.Mirel, out var mirel) || mirel == null))
            return -1;
        return events.GetDaysUntilEvent(currentEvent);
    }

    private static bool TryParseEvent(
        string eventName,
        out CurrentEvent currentEvent)
    {
        string name = eventName?.Trim() ?? "";
        if (EventsByName.TryGetValue(name, out currentEvent))
            return true;

        if (ReserveWarning("invalid-event", name, out bool last))
            WriteWarning($"Unknown Lua routine event name \"{name}\". Expected {EventNames}.", last);
        return false;
    }

    private static bool TryResolveNpc(
        string npcName,
        out NeuralNPC npc)
    {
        npc = null!;
        string trimmedName = npcName?.Trim() ?? "";
        if (trimmedName.Length == 0 || NeuralNPC.neuralNPCs == null)
        {
            WarnUnknownNpc(trimmedName);
            return false;
        }

        if (NpcsByName.TryGetValue(trimmedName, out NPCName parsedName))
        {
            if (parsedName >= NPCName.CustomNPCSlot1)
            {
                if (ReserveWarning("npc-slot", trimmedName, out bool last))
                    WriteWarning($"Use the custom NPC's given name in Lua instead of the save-specific slot {parsedName}.", last);
                return false;
            }
            if (NeuralNPC.neuralNPCs.TryGetValue(parsedName, out npc) && npc != null)
                return true;
        }

        // Base names are already indexed. Check the live custom handlers so
        // misses need no GetComponent calls and names cannot survive save swaps.
        foreach (CustomNPCHandler handler in CustomNPCHandler.customNPCHandlers)
        {
            if (handler != null && handler.slot >= NPCName.CustomNPCSlot1 &&
                string.Equals(handler.customContentName, trimmedName, StringComparison.OrdinalIgnoreCase) &&
                NeuralNPC.neuralNPCs.TryGetValue(handler.slot, out var candidate) && candidate != null &&
                candidate.TryGetComponent(out CustomNPCHandler current) && current == handler)
            {
                npc = candidate;
                return true;
            }
        }

        WarnUnknownNpc(trimmedName);
        npc = null!;
        return false;
    }

    private static void WarnUnknownNpc(string npcName)
    {
        if (ReserveWarning("unknown-npc", npcName, out bool last))
            WriteWarning($"Lua routine query could not find a loaded NPC named \"{npcName}\".", last);
    }

    private static void WarnNpcQueryFailure(
        string query,
        string npcName,
        Exception exception)
    {
        WarnOnce(
            $"npc-query:{query}:{npcName}",
            $"Lua routine NPC query for \"{npcName}\" failed: " +
            exception.Message);
    }

    private static void WarnOnce(string key, string message)
    {
        if (ReserveWarning("query", key, out bool last))
            WriteWarning(message, last);
    }

    private static bool ReserveWarning(string category, string value, out bool last)
    {
        lock (WarningLock)
        {
            last = false;
            if (EmittedWarnings.Count >= MaxDistinctWarnings || !EmittedWarnings.Add((category, value)))
                return false;
            last = EmittedWarnings.Count == MaxDistinctWarnings;
            return true;
        }
    }

    private static void WriteWarning(string message, bool last)
    {
        if (last)
            message += " Further Lua query warnings are suppressed for this session.";
        Log?.LogWarning(message);
    }
}
