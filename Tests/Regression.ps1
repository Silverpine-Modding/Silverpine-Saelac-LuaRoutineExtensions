#Requires -Version 7.4
# Run in a fresh pwsh process, outside Unity, after a Release build.
# These checks use Silverpine's own managed code, not the installed plugin or any save.
$ErrorActionPreference = 'Stop'
$project = Split-Path -Parent $PSScriptRoot
$game = (Resolve-Path -LiteralPath (Join-Path $project '../..')).Path
$reviewManaged = Join-Path $game 'Silverpine_Data/Managed'
$reviewCore = Join-Path $game 'BepInEx/core'
$reviewResolver = [System.ResolveEventHandler] {
    param($sender, $eventArgs)
    $simpleName = [Reflection.AssemblyName]::new($eventArgs.Name).Name + '.dll'
    foreach ($directory in @($reviewManaged, $reviewCore)) {
        $candidate = Join-Path $directory $simpleName
        if (Test-Path -LiteralPath $candidate) { return [Reflection.Assembly]::LoadFrom($candidate) }
    }
    return $null
}
[AppDomain]::CurrentDomain.add_AssemblyResolve($reviewResolver)
$reviewGame = [Reflection.Assembly]::LoadFrom((Join-Path $reviewManaged 'Assembly-CSharp.dll'))
$reviewPlugin = [Reflection.Assembly]::LoadFrom((Join-Path $project 'bin/Release/netstandard2.1/LuaRoutineExtensions.dll'))
$pt = $reviewPlugin.GetType('LuaRoutineExtensions.Plugin',$true)
$privateStatic = [Reflection.BindingFlags]'NonPublic, Static'
$luaType = $reviewGame.GetType('LuaEntity',$true)
$registry = $luaType.GetField('luaAccessibleFunctions',$privateStatic).GetValue($null)
$functions = @($pt.GetMethod('CreateFunctions',$privateStatic).Invoke($null,@()))
if ($functions.Count -ne 6) { throw 'Expected six public Lua functions' }
foreach ($function in $functions) { $registry.Add($function) }
$docType = $reviewPlugin.GetType('LuaRoutineExtensions.RoutineDocumentation',$true)

$privateInstance = [Reflection.BindingFlags]'NonPublic, Instance'
# Only call managed methods on these stand-ins. The nonzero marker bypasses
# Unity's native destroyed-object check; it is NOT a native engine object.
function New-GameReference([type]$referenceType) {
    $reference = [System.Runtime.CompilerServices.RuntimeHelpers]::GetUninitializedObject($referenceType)
    [UnityEngine.Object].GetField('m_CachedPtr', $privateInstance).SetValue($reference, [intptr]1)
    return $reference
}
$world = New-GameReference ([WorldInfoManager])
[WorldInfoManager]::Instance = $world
$turns = [WorldInfoManager].GetField('<TotalTurnCount>k__BackingField', $privateInstance)
$events = New-GameReference ([CurrentEventsSystem])
[CurrentEventsSystem]::Instance = $events
$mirel = New-GameReference ([NeuralNPC])
[NeuralNPC].GetField('npcName').SetValue($mirel, [NPCName]::Mirel)
$npcs = [NeuralNPC].GetField('neuralNPCs').GetValue($null)
$npcs[[NPCName]::Mirel] = $mirel
$entity = New-GameReference $luaType
$luaType.GetMethod('Start',$privateInstance).Invoke($entity,@())
$state = $luaType.GetField('luaState',$privateInstance).GetValue($entity)
$patch = $reviewPlugin.GetType('LuaRoutineExtensions.WeekdayCompatibilityPatch').GetMethod('Postfix',$privateStatic)
$patch.Invoke($null,@($state))
function Invoke-RoutineLua([string]$code) {
   [Lua.LuaStateExtensions]::DoStringAsync($state,$code,'routine-test',[Threading.CancellationToken]::None).GetAwaiter().GetResult()
}

# 420 days cover all combinations of the 4, 5, 6 and 7 day event periods.
$eventTypes = [Enum]::GetValues([CurrentEvent])
$parts = foreach ($event in $eventTypes) { "Events.IsActive('$event'), Events.GetDaysUntil('$event')" }
$eventCode = 'return ' + ($parts -join ', ') + ', World.GetCurrentDayOfWeek(), World.GetWeekday()'
$checked = 0
foreach ($profile in @('no-keys', 'keys', 'absent')) {
    [NeuralNPC].GetField('givenKeys').SetValue($mirel, ($profile -eq 'keys'))
    if ($profile -eq 'absent') { $null = $npcs.Remove([NPCName]::Mirel) }
    foreach ($day in 0..419) {
        $turns.SetValue($world, $day * 2880)
        $values = Invoke-RoutineLua $eventCode
        $index = 0
        foreach ($event in $eventTypes) {
            $missing = $profile -eq 'absent'
            if ($missing -and $event -eq [CurrentEvent]::MirelAtTavern) {
                $days = -1
                $active = $false
            } else {
                $days = $events.GetDaysUntilEvent($event)
                $active = if ($missing) { $days -eq 0 } else { $events.IsEventActive($event) }
            }
            if ($values[$index].ToString() -ne $active.ToString() -or $values[$index+1].ToString() -ne $days.ToString()) {
                throw "event mismatch $day $profile $event"
            }
            $index += 2
            $checked += 2
        }
        if ($values[$index].ToString() -cne $values[$index+1].ToString() -or $values[$index].ToString() -cne $world.GetDayOfWeek().ToString()) { throw "weekday mismatch $day $profile" }
    }
}
$npcs[[NPCName]::Mirel] = $mirel
$turns.SetValue($world, 0)
"$checked stock event checks and 1260 weekday checks passed"

$null = Invoke-RoutineLua @'
for _, f in ipairs({ Events.IsActive, NPC.HasGivenKeys, NPC.IsVendorActive, NPC.IsWithinDistance, NPC.IsBaseRoutineActivity }) do
    assert(f() == false)
    assert(f(nil) == false)
    assert(f({}) == false)
    assert(f(false) == false)
    assert(f("Mirel", nil) == false)
end
assert(Events.GetDaysUntil(nil)==-1 and Events.GetDaysUntil()==-1 and Events.GetDaysUntil({})==-1)
assert(NPC.IsWithinDistance("Mirel","Mirel")==false)
assert(NPC.IsWithinDistance("Mirel","Mirel",{})==false)
assert(NPC.IsBaseRoutineActivity("Mirel",{})==false)
assert(Events.GetDaysUntil("HaydensDayOff")==6)
'@
'Invalid Lua argument checks passed'

$distance = $pt.GetMethod('WithinTileDistance',$privateStatic)
foreach ($x in 0..20) {
    foreach ($y in 0..20) {
        $delta = [Math]::Sqrt($x * $x + $y * $y)
        $a = [UnityEngine.Vector2Int]::new(0,0)
        $b = [UnityEngine.Vector2Int]::new($x,$y)
        if (!$distance.Invoke($null,@($a,$b,$delta)) -or $distance.Invoke($null,@($b,$a,[Math]::BitDecrement($delta)))) { throw "tile boundary $x $y" }
    }
}
if (!$distance.Invoke($null,@([UnityEngine.Vector2Int]::new([int]::MinValue,0),[UnityEngine.Vector2Int]::new([int]::MaxValue,0),4294967295.0))) {throw 'coordinate overflow'}
[NeuralNPC].GetField('givenKeys').SetValue($mirel,$true)
$null = Invoke-RoutineLua @'
assert(NPC.HasGivenKeys(" mIrEl "))
assert(not NPC.HasGivenKeys("customnpcslot1"))
assert(not NPC.IsWithinDistance("Mirel","Mirel",-1))
assert(not NPC.IsWithinDistance("Mirel","Mirel",0/0))
assert(not NPC.IsWithinDistance("Mirel","Mirel",math.huge))
assert(not NPC.IsBaseRoutineActivity("Unknown","working"))
assert(not NPC.IsVendorActive("Unknown"))
assert(not Events.IsActive("1"))
assert(Events.GetDaysUntil("HaydensDayOff,OrsonAtTavern")==-1)
assert(Events.GetDaysUntil(" hAYdensDayOff ")==6)
for i=1,500 do assert(not Events.IsActive("invalid"..i)) end
'@
if ($pt.GetField('EmittedWarnings',$privateStatic).GetValue($null).Count -ne 64) {throw 'warning cap'}
[WorldInfoManager]::Instance = $null
$null = Invoke-RoutineLua 'assert(not Events.IsActive("HaydensDayOff") and Events.GetDaysUntil("HaydensDayOff")==-1)'
[CurrentEventsSystem]::Instance = $null
$null = Invoke-RoutineLua 'assert(not Events.IsActive("OrsonAtTavern") and Events.GetDaysUntil("OrsonAtTavern")==-1)'
'Distance, argument values, names, missing state, warning cap passed'

$example = Get-Content -LiteralPath (Join-Path $project 'Examples/daily-routine.lua') -Raw
$checkExample = @'
local realNPC, realEvents = NPC, Events
local seen = {}
for mode=1,4 do
    if mode == 1 then
        NPC, Events = nil, nil
    elseif mode == 2 then
        NPC, Events = {}, {}
    else
        NPC = {IsVendorActive = function(name) return mode == 4 end}
        Events = {IsActive = function(name) return mode == 4 and name == "OrsonAtTavern" end}
    end
    for day=1,15 do
        World.GetCurrentDay = function() return day end
        for hour=0,23 do
            local actual = GetTargetRoutineID(hour)
            local expected = "silverpine_leisure"
            if hour >= 22 or hour < 6 then expected = "sleep"
            elseif hour == 7 or hour == 12 or hour == 18 then expected = "eating"
            elseif mode==4 and (hour == 9 or hour == 10) and day%3==0 then expected="sample_bakery_visit"
            elseif mode==4 and hour==13 and day%5==0 then expected="sample_herbalist_visit"
            elseif hour>=8 and hour<18 then expected="working"
            elseif mode==4 and hour>=19 then expected="sample_tavern_visit" end
            assert(actual==expected, "wrong sample result " .. actual)
            seen[actual] = true
        end
    end
end
NPC, Events = realNPC, realEvents
local count = 0
for k,v in pairs(seen) do count=count+1 end
assert(count == 7)
'@
$null = Invoke-RoutineLua ($example + "`n" + $checkExample)
$null = Invoke-RoutineLua 'World.GetWeekday = function() return "other mod" end'
$patch.Invoke($null,@($state))
$null = Invoke-RoutineLua 'assert(World.GetWeekday() == "other mod")'
"1440 sample schedule checks and preexisting alias preservation passed"

$gp = $reviewPlugin.GetType('LuaRoutineExtensions.RoutineGenerationPromptPatch')
$validate = $gp.GetMethod('ValidateGenerationAsync',$privateStatic)
function Check-Response([string]$source) {
    $resultTask = $validate.Invoke($null,@([Threading.Tasks.Task]::FromResult($source)))
    return $resultTask.GetAwaiter().GetResult()
}
$good = 'function GetTargetRoutineID(hour) return "sleep" end'
$fenced = '```lua' + "`r`n" + $good + "`r`n" + '```'
if ((Check-Response $fenced) -cne $good) {throw 'echoed Lua fence'}
$cancelled = [Threading.Tasks.Task]::FromCanceled[string]([Threading.CancellationToken]::new($true))
if (!$validate.Invoke($null,@($cancelled)).IsCanceled) {throw 'lost inference cancellation'}
$failure = [InvalidOperationException]::new('inference failed')
$failed = [Threading.Tasks.Task]::FromException[string]($failure)
if ($validate.Invoke($null,@($failed)).Exception.InnerException -ne $failure) {throw 'lost inference error'}
foreach ($name in @('GetTargetRoutineIDs','GetTargetRoutineId','GetTargetRoutineID')) {
    $fixed = Check-Response ($good.Replace('GetTargetRoutineID',$name) + ' ``` ')
    if ($fixed -cne $good) {throw "header $name => $fixed"}
}
foreach ($bad in @('function GetTargetRoutineIDExtra(hour) return 3 end', 'function GetTargetRoutineID.foo(hour) return 3 end','function GetTargetRoutineID(hour) if hour then return "x" end','function GetTargetRoutineID(hour) break end', 'function GetTargetRoutineID(hour) return "x" -- end','')) {
    $rejected = $false
    try { $null = Check-Response $bad } catch { $rejected = $true }
    if (!$rejected) {throw "accepted $bad"}
}
$nested = 'function GetTargetRoutineID(h) local function nested() return "working" end return nested() end'
if ((Check-Response $nested) -cne $nested) {throw 'nested helper changed'}
'Generated Lua checks passed'

$prefix = $gp.GetMethod('Prefix',$privateStatic)
$postfix = $gp.GetMethod('Postfix',$privateStatic)
$enrich = $docType.GetMethod('Enrich',$privateStatic)
$stock = $docType.GetField('StockVarietyInstruction',$privateStatic).GetRawConstantValue()
$guidance = $docType.GetField('GuidanceHeader',$privateStatic).GetRawConstantValue()
$context = 'The Lua chunk must define a function with the header "GetTargetRoutineID(hour)" in the global environment.' + "`nIDs:`n" + '"test_routine"'
$request = 'Create a daily routine script for an NPC with the following character description:'
$quote = "Use the --- CONTEXT --- section for the allowed IDs. $guidance`n--- CONTEXT ---`n`nA quoted label in documentation."
$foreign = [LuaAccessibleFunction]::new('Other',$registry[0].luaFunction,'Inspect()','No input.', $quote)
$registry.Insert(1,$foreign)
$vendor = $functions | Where-Object fullName -eq 'IsVendorActive(npcName)'
$edited = [LuaAccessibleFunction]::new('NPC',$vendor.luaFunction,$vendor.fullName,'Third-party input.', $vendor.outputDocumentation)
$registry.Insert(2,$edited)
$lore = "Character wants Game.GetCurrentDay() and literally $stock`n--- CONTEXT ---`n`nGetTargetRoutineID(hour)"
$original = [LuaEntity]::GetDocumentation([Func[string]]{ $context })
foreach ($ending in @("`n", "`r`n")) {
    $doc = $original.Replace("`n",$ending)
    $full = $enrich.Invoke($null,@($doc))
    if (!$full.Contains($quote.Replace("`n",$ending)) -or !$full.Contains($guidance + $ending + '1. Output') -or !$full.EndsWith($context.Replace("`n",$ending)) -or $full.Contains('GetWeekday')) {throw 'editor context, quoting, or hidden alias'}
    if ($enrich.Invoke($null,@($full)) -cne $full) {throw 'duplicate guidance'}
    $tail = $ending + $ending + $request + $ending + $lore + $ending + $ending
    $message = $full + $tail + $stock + " `t`r`n"
    $dialog = [Collections.Generic.List[string]]::new()
    $dialog.Add($message)
    $args1 = [object[]]@($dialog,$false)
    $prefix.Invoke($null,$args1)
    $prompt = $args1[0][0]
    if (!$prompt.Contains('Third-party input.' + $ending + 'Output: ' + $vendor.outputDocumentation)) {
        throw 'rewrote another mod''s documentation'
    }
    if (!$args1[1] -or $dialog[0] -cne $message -or $prompt.Contains('1. Output only Lua') -or !$prompt.Contains('active today, false if invalid') -or !$prompt.Contains($tail) -or !$prompt.EndsWith("ending with end. `t`r`n") -or !$prompt.Contains($quote.Replace("`n",$ending))) {throw 'compaction or preservation failed'}
    if ($ending.Length -eq 2 -and $prompt.Replace($lore,'') -match '(?<!\r)\n') {throw 'mixed newlines'}
    $args2 = [object[]]@($args1[0],$false)
    $prefix.Invoke($null,$args2)
    if ($args2[1] -or ![object]::ReferenceEquals($args1[0],$args2[0])) {throw 'prompt not idempotent'}
    $task = [Threading.Tasks.Task]::FromResult('function GetTargetRoutineIDs(hour) return "working" end')
    $returnArgs = [object[]]@($args1[1], $task)
    $postfix.Invoke($null,$returnArgs)
    if ($returnArgs[1].GetAwaiter().GetResult() -cne 'function GetTargetRoutineID(hour) return "working" end') {throw 'selector not corrected'}
    "Editor $($full.Length) chars, generation $($message.Length) -> $($prompt.Length) chars"
}
$unrelated = [Collections.Generic.List[string]]::new()
$unrelated.Add($null)
$unrelated.Add($original + " not a routine " + $stock)
$unrelated.Add($request + $stock)
$check = [object[]]@($unrelated,$true)
$prefix.Invoke($null,$check)
if ($check[1] -or ![object]::ReferenceEquals($check[0],$unrelated)) {throw 'unrelated dialog changed'}
$returnArgs = [object[]]@($false,$task)
$postfix.Invoke($null,$returnArgs)
if (![object]::ReferenceEquals($returnArgs[1],$task)) {throw 'unrelated result wrapped'}
'Prompt and Harmony argument checks passed'
