// Writes The Bazaar's run state to disk every time the server pushes an update, and takes
// commands from disk, so a script (or a language model) can read and play the game without
// looking at the screen.
//
//   BepInEx/bazaar_state/state.json      the latest full snapshot (replaced atomically)
//   BepInEx/bazaar_state/states.jsonl    every snapshot, one per line
//   BepInEx/bazaar_state/messages.jsonl  every server message as received (combat logs included)
//   BepInEx/bazaar_state/cmd/*.json      commands to run, oldest first; deleted once taken
//   BepInEx/bazaar_state/results.jsonl   what happened to each command
//   BepInEx/bazaar_state/actions.jsonl   every move sent to the server, by hand or by command, and its answer
//   BepInEx/bazaar_state/toasts.jsonl    one line per move answered, page change, fight result and new day,
//                                        shown in the top-right corner by toast.py
//   BepInEx/bazaar_state/video/          the game's own frames while a run is played by hand, each frame timed
//   BepInEx/bazaar_state/shots/          labelled screenshots, only while capture.flag exists
//
// The snapshot is read back from the client's own model (Data.Run, Data.CurrentState,
// Data.Entities) after the game has merged the message, so it is always the whole state,
// not a delta. Template ids resolve against GameData on the reader's side.
//
// Cards a message spawns (a shop's goods, loot) only enter Data.Entities later, when the
// client plays the message's events, so the plugin also re-reads the model twice a second
// and writes another snapshot (source "poll") whenever anything in it changed.
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Collections.Concurrent;
using System.Diagnostics;
using System.Threading;
using BazaarGameClient.Domain.Models;
using BazaarGameClient.Domain.Models.Cards;
using BazaarGameShared.Domain.Core;
using BazaarGameShared.Domain.Core.Types;
using BazaarGameShared.Infra.Messages;
using BepInEx;
using BepInEx.Logging;
using HarmonyLib;
using Newtonsoft.Json;
using Newtonsoft.Json.Converters;
using Newtonsoft.Json.Linq;
using TheBazaar;

namespace BazaarStateDump;

[BepInPlugin("com.alphabazaar.plugin", "AlphaBazaar", "0.3.0")]
public sealed class StateDumpPlugin : BaseUnityPlugin
{
    internal static ManualLogSource Log = null!;

    internal static string OutDir = "";

    private void Awake()
    {
        Log = Logger;
        OutDir = Path.Combine(Paths.BepInExRootPath, "bazaar_state");
        Directory.CreateDirectory(Path.Combine(OutDir, "cmd"));
        var harmony = _harmony = new Harmony("com.alphabazaar.plugin");
        harmony.PatchAll(typeof(Hooks));
        harmony.Patch(AccessTools.Method(typeof(Cmd).Assembly.GetType("TheBazaar.NetMessageProcessor"), "ReceiveOrQueue"),
            prefix: new HarmonyMethod(typeof(Hooks), nameof(Hooks.BeforeMessage)));
        // While a bot plays or captures, the real mouse resting on the game window must not lift a
        // card and open its tooltip over the others: hovering is ignored (nobody is playing by hand).
        foreach (var type in typeof(CardController).Assembly.GetTypes().Where(t => typeof(CardController).IsAssignableFrom(t)))
            foreach (var name in new[] { "OnPointerEnter", "OnPointerMove" })
                if (AccessTools.DeclaredMethod(type, name) is { IsAbstract: false } method)
                    harmony.Patch(method, prefix: new HarmonyMethod(typeof(Hooks), nameof(Hooks.BeforeHover)));
        Visuals.Patch(harmony);
        Actions.Patch(harmony);
        Helpers.Load(Path.GetDirectoryName(Info.Location)!);
        Helpers.StartToasts();
        StartCoroutine(Video.Loop());
        Log.LogInfo($"writing run state to {OutDir}");
        AutoStart.Begin();
    }

    private void OnApplicationQuit()
    {
        Video.Stop();
        Helpers.StopToasts();
    }

    private Harmony? _harmony;
    private float _nextPoll;
    private float _nextCommand;

    private void Update()
    {
        var now = UnityEngine.Time.unscaledTime;
        if (now >= _nextCommand)
        {
            _nextCommand = now + 0.1f;
            Commands.Poll();
        }
        if (now >= _nextPoll)
        {
            _nextPoll = now + 0.5f;
            Autoplay.Refresh();
            Dump.Poll();
            Events.Poll();
            Dump.Guard("visuals", Visuals.Audit);
            Dump.Guard("hints", Visuals.Hints);
            Capture.Poll(this);
        }
    }
}

/// <summary>
/// Optional autostart (BepInEx/plugins/BazaarStateDump/autostart.json, written by scripts/setup_windows.ps1):
/// once the game has written its first snapshot this starts the Python driver (python/live_rl/drive.py),
/// which opens the HUD window — starting the game is then all it takes. The driver waits at the menu until
/// a run is going (--wait-run), so nothing in the game is clicked for you. A fresh driver.lock in the state
/// folder (a driver already running, started here or by hand) stops a second one. Delete autostart.json to
/// switch this off.
/// </summary>
internal static class AutoStart
{
    private static DateTime _lastLaunch = DateTime.MinValue;

    internal static void Begin()
    {
        try
        {
            var config = ConfigPath;
            if (!File.Exists(config)) return;
            var startedUtc = DateTime.UtcNow;
            var stateFile = Path.Combine(StateDumpPlugin.OutDir, "state.json");
            new Thread(() => Watch(config, startedUtc, stateFile)) { IsBackground = true, Name = "AlphaBazaarAutoStart" }.Start();
        }
        catch (Exception e)
        {
            StateDumpPlugin.Log.LogWarning($"autostart: {e.Message}");
        }
    }

    private static string ConfigPath
    {
        get
        {
            var dir = Path.GetDirectoryName(typeof(StateDumpPlugin).Assembly.Location);
            if (string.IsNullOrEmpty(dir)) dir = Path.Combine(Paths.BepInExRootPath, "plugins", "BazaarStateDump");
            return Path.Combine(dir, "autostart.json");
        }
    }

    private static void Watch(string config, DateTime startedUtc, string stateFile)
    {
        // 1. wait for the game to be up far enough to write this session's first snapshot
        while (true)
        {
            Thread.Sleep(1000);
            try
            {
                var state = new FileInfo(stateFile);
                if (state.Exists && state.LastWriteTimeUtc >= startedUtc.AddSeconds(-2)) break;
            }
            catch (Exception) { /* next second */ }
        }
        // 2. keep one driver alive for the whole session: the driver refreshes driver.lock every 2 s; when
        //    the lock is missing or stale (driver exited: unsupported hero, crash, ...) start it again,
        //    at most once per 30 s. Delete autostart.json to switch all of this off.
        while (true)
        {
            try
            {
                var lockFile = new FileInfo(Path.Combine(StateDumpPlugin.OutDir, "driver.lock"));
                var running = lockFile.Exists && (DateTime.UtcNow - lockFile.LastWriteTimeUtc).TotalSeconds < 20;
                if (!running && (DateTime.UtcNow - _lastLaunch).TotalSeconds >= 30)
                {
                    _lastLaunch = DateTime.UtcNow;
                    Launch(config);
                }
            }
            catch (Exception e)
            {
                _lastLaunch = DateTime.UtcNow;  // back off before trying again
                StateDumpPlugin.Log.LogWarning($"autostart: {e.Message}");
            }
            Thread.Sleep(5000);
        }
    }

    private static void Launch(string config)
    {
        var cfg = JObject.Parse(File.ReadAllText(config));
        var exe = (string?)cfg["python"];
        var script = (string?)cfg["script"];
        if (string.IsNullOrEmpty(exe) || !File.Exists(exe) || string.IsNullOrEmpty(script) || !File.Exists(script))
            throw new InvalidOperationException($"python/script not found: {exe}, {script}");
        // The child inherits the game's environment: set the driver's variables here rather than per process.
        if (cfg["env"] is JObject env)
            foreach (var p in env.Properties())
                Environment.SetEnvironmentVariable(p.Name, (string?)p.Value ?? "");
        var argv = new List<string> { script };
        if (cfg["args"] is JArray list) argv.AddRange(list.Select(a => (string?)a ?? ""));
        if ((string?)cfg["log"] is { Length: > 0 } log) { argv.Add("--log"); argv.Add(log); }
        var psi = new ProcessStartInfo(exe)
        {
            UseShellExecute = false,
            CreateNoWindow = true,
            WorkingDirectory = (string?)cfg["cwd"] ?? Path.GetDirectoryName(script)!,
            Arguments = string.Join(" ", argv.Select(Quote)),
        };
        var process = Process.Start(psi);
        StateDumpPlugin.Log.LogInfo($"autostart: driver started (pid {process?.Id}): {exe} {psi.Arguments}");
    }

    private static string Quote(string arg) =>
        arg.Length > 0 && arg.IndexOfAny(new[] { ' ', '\t', '"' }) < 0 ? arg : "\"" + arg.Replace("\"", "\\\"") + "\"";
}

[HarmonyPatch]
internal static class Hooks
{
    [HarmonyPostfix]
    [HarmonyPatch(typeof(Data), nameof(Data.UpdateFromGameSimAsync))]
    private static void AfterGameSim() => Dump.Write("sim");

    [HarmonyPostfix]
    [HarmonyPatch(typeof(Data), nameof(Data.UpdateFromStateSync))]
    private static void AfterStateSync() => Dump.Write("sync");

    // Every message the server sends passes here first, aggregates and combat logs included.
    internal static void BeforeMessage(object message) => Dump.Message(message);

    internal static bool BeforeHover() => !Visuals.PointerOff;

    // Hovering a card during a fight slows time to a stop. With nobody at the screen the
    // pointer can rest on a card and freeze the fight forever, so autoplay switches it off.
    [HarmonyPrefix]
    [HarmonyPatch(typeof(GameServiceManager), nameof(GameServiceManager.StartOrReverseTimeLerp))]
    private static bool BeforeTimeLerp(bool slowDown) => !(slowDown && Autoplay.On);
}

/// <summary>autoplay.flag in the state folder: a bot is playing, so hover pauses are switched off.
/// video.flag as well: the bot's run is filmed like one played by hand.</summary>
internal static class Autoplay
{
    internal static bool On, Filmed, NoAutoVideo, FilmHud;

    private static bool? _ranInBackground;

    internal static void Refresh()
    {
        On = File.Exists(Path.Combine(StateDumpPlugin.OutDir, "autoplay.flag"));
        Filmed = File.Exists(Path.Combine(StateDumpPlugin.OutDir, "video.flag"));
        NoAutoVideo = File.Exists(Path.Combine(StateDumpPlugin.OutDir, "no_video.flag"));
        FilmHud = File.Exists(Path.Combine(StateDumpPlugin.OutDir, "film_hud.flag"));
        var game = Singleton<GameServiceManager>.Instance;
        if (On && game != null && game.GamePaused)
            game.PauseOrUnpauseGame(false);
        // The Mac player stops (no frames, no commands) as soon as another app is in front; a bot's
        // run goes on while the person at the computer uses something else. Running is not enough:
        // macOS then naps the process (10-26: 0-5 frames a second, minutes without one, the board
        // drawn half a minute behind the state), so the process also holds an activity that
        // keeps App Nap off, the way a media player does while it plays. Both end with the flag.
        if (On && _ranInBackground == null)
        {
            _ranInBackground = UnityEngine.Application.runInBackground;
            UnityEngine.Application.runInBackground = true;
            Dump.Guard("no app nap", NoAppNap.Begin);
        }
        else if (!On && _ranInBackground is bool before)
        {
            UnityEngine.Application.runInBackground = before;
            _ranInBackground = null;
            Dump.Guard("no app nap", NoAppNap.End);
        }
    }
}

/// <summary>[NSProcessInfo beginActivityWithOptions:reason:] through the Objective-C runtime: while the
/// token is held macOS does not nap or throttle the game, in front or not.</summary>
internal static class NoAppNap
{
    private const string ObjC = "/usr/lib/libobjc.A.dylib";
    [System.Runtime.InteropServices.DllImport(ObjC)] private static extern IntPtr objc_getClass(string name);
    [System.Runtime.InteropServices.DllImport(ObjC)] private static extern IntPtr sel_registerName(string name);
    [System.Runtime.InteropServices.DllImport(ObjC, EntryPoint = "objc_msgSend")] private static extern IntPtr Send(IntPtr receiver, IntPtr selector);
    [System.Runtime.InteropServices.DllImport(ObjC, EntryPoint = "objc_msgSend")] private static extern IntPtr Send(IntPtr receiver, IntPtr selector, IntPtr arg);
    [System.Runtime.InteropServices.DllImport(ObjC, EntryPoint = "objc_msgSend")] private static extern IntPtr SendBytes(IntPtr receiver, IntPtr selector, byte[] utf8z);
    [System.Runtime.InteropServices.DllImport(ObjC, EntryPoint = "objc_msgSend")] private static extern IntPtr Send(IntPtr receiver, IntPtr selector, ulong options, IntPtr reason);

    // NSActivityUserInitiatedAllowingIdleSystemSleep | NSActivityLatencyCritical
    private const ulong Options = 0x00EFFFFFUL | 0xFF00000000UL;
    private static IntPtr _token;

    internal static void Begin()
    {
        if (_token != IntPtr.Zero || UnityEngine.Application.platform != UnityEngine.RuntimePlatform.OSXPlayer)
            return;
        var info = Send(objc_getClass("NSProcessInfo"), sel_registerName("processInfo"));
        var reason = SendBytes(objc_getClass("NSString"), sel_registerName("stringWithUTF8String:"),
            System.Text.Encoding.UTF8.GetBytes("a bot is playing (autoplay.flag)\0"));
        _token = Send(info, sel_registerName("beginActivityWithOptions:reason:"), Options, reason);
        if (_token != IntPtr.Zero)
            Send(_token, sel_registerName("retain"));
        StateDumpPlugin.Log.LogInfo($"App Nap off while the bot plays: {(_token != IntPtr.Zero ? "yes" : "no")}");
    }

    internal static void End()
    {
        if (_token == IntPtr.Zero)
            return;
        Send(Send(objc_getClass("NSProcessInfo"), sel_registerName("processInfo")), sel_registerName("endActivity:"), _token);
        Send(_token, sel_registerName("release"));
        _token = IntPtr.Zero;
        StateDumpPlugin.Log.LogInfo("App Nap back on");
    }
}

/// <summary>
/// What a bot-played run looks like on screen (and in the video). Commands go straight to AppState,
/// so three things a player never meets have to be handled here:
///  - The real mouse. The UI input module raycasts from wherever the pointer rests, every frame,
///    even with nobody at the window: the card under it lifts, grows and opens its tooltip, again
///    for every card that lands in that socket. While a bot plays (or captures), raycasts find
///    nothing, so hovers end and no new ones start; the old built-in mouse messages are ignored too.
///    pointer.jsonl says what the pointer was resting on (what it would have hovered).
///  - Timing. The game lets a player drag or click only when BoardManager.AllowInteraction holds
///    (nothing dealt, flipped, flying or waiting on the server); Commands hold a move until then.
///  - The stash. Stash cards are switched off while the stash is closed, and a player can only move
///    one out with the stash open; a command moves it with the stash closed, and the card then sat
///    invisible in its board socket until the next full redraw (after the next fight). It is switched
///    on when it lands on the board.
/// Audit() repairs whatever is still off once the board is at rest, and Hints() closes the hint
/// bubbles a player would click away. Every repair goes to visual_fixes.jsonl.
/// </summary>
internal static class Visuals
{
    /// <summary>Nobody plays by hand: the physical mouse is ignored.</summary>
    internal static bool PointerOff => Autoplay.On || Capture.On;

    private static readonly FieldInfo? MoveSequence = AccessTools.Field(typeof(CardController), "MoveSequence");
    private static readonly string[] MouseMessages = { "OnMouseOver", "OnMouseEnter", "OnMouseDown", "OnMouseDrag", "OnMouseUp", "OnMouseUpAsButton" };

    internal static void Patch(Harmony harmony)
    {
        // Each on its own: a game update that renames one leaves the others (and the plugin) working.
        Dump.Guard("patch raycast", () => harmony.Patch(
            AccessTools.Method(typeof(UnityEngine.EventSystems.EventSystem), nameof(UnityEngine.EventSystems.EventSystem.RaycastAll)),
            postfix: new HarmonyMethod(typeof(Visuals), nameof(AfterRaycast))));
        // Unity's own mouse messages (OnMouseOver: a card's tooltip) do not go through the event system.
        foreach (var type in Types(typeof(CardController).Assembly).Where(t => typeof(UnityEngine.MonoBehaviour).IsAssignableFrom(t)))
            foreach (var name in MouseMessages)
                if (type.GetMethod(name, BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.DeclaredOnly, null, Type.EmptyTypes, null)
                        is { IsAbstract: false } method)
                    Dump.Guard("patch " + name, () => harmony.Patch(method, prefix: new HarmonyMethod(typeof(Hooks), nameof(Hooks.BeforeHover))));
        Dump.Guard("patch card moved", () => harmony.Patch(AccessTools.Method(typeof(BoardManager), "OnCardMovedLocal"),
            postfix: new HarmonyMethod(typeof(Visuals), nameof(AfterCardMoved))));
    }

    private static List<Type> Types(Assembly assembly)
    {
        try { return assembly.GetTypes().ToList(); }
        catch (ReflectionTypeLoadException e) { return e.Types.Where(t => t != null).ToList()!; }
    }

    private static string? _pointerOver;

    private static void AfterRaycast(UnityEngine.EventSystems.PointerEventData eventData, List<UnityEngine.EventSystems.RaycastResult> raycastResults)
    {
        if (!PointerOff || raycastResults.Count == 0)
            return;
        var over = raycastResults.Select(r => r.gameObject).FirstOrDefault(g => g != null);
        var name = over == null ? null : over.name;
        if (name != _pointerOver)
        {
            _pointerOver = name;
            var card = over == null ? null : over.GetComponentInParent<CardController>();
            Dump.Append("pointer.jsonl", JsonConvert.SerializeObject(new
            {
                t = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(),
                x = (int)eventData.position.x, y = (int)eventData.position.y, over = name,
                card = card?.CardData?.Template?.InternalName, section = card?.boardSection.ToString(),
            }));
        }
        raycastResults.Clear();
    }

    /// <summary>A card moved onto the board out of a closed stash keeps the stash's "switched off".</summary>
    private static void AfterCardMoved(ItemCard data) => Dump.Guard("card moved", () =>
    {
        if (data == null || !Data.Entities.TryGetValue(data.InstanceId, out var card) || card.Section != EInventorySection.Hand)
            return;
        if (Data.CardAndSkillLookup.GetCardController(card) is ItemController item && !item.gameObject.activeSelf)
        {
            item.gameObject.SetActive(true);
            Fixed("shown_from_stash", item);
        }
    });

    /// <summary>Whether a command needs the stash open (true), closed (false), or either (null).</summary>
    internal static bool? StashWanted(string op, JObject command)
    {
        var card = Data.GetCard((string?)command["id"] ?? "") as ItemCard;
        var toStash = (string?)command["section"] == "Stash";
        switch (op)
        {
            case "move":
                return card?.Section == EInventorySection.Stash || toStash ? true : null;
            case "sell":
                return card?.Section == EInventorySection.Stash ? true : null;
            case "select_item":
                // With the stash open the shop's cards are hidden and cannot be picked up (ItemController.CanBeginMove);
                // a player buys into the stash by dropping the card on the closed chest.
                return false;
            case "select_encounter" or "reroll" or "exit" or "select_skill" or "pedestal":
                return false;
            default:
                return null;
        }
    }

    /// <summary>Opens or closes the stash the way a click on the chest does; false when the game would not.</summary>
    internal static bool ToggleStash(bool open, string command)
    {
        var board = Singleton<BoardManager>.Instance;
        if (board == null || !board.AllowInteraction || AppState.CurrentState is ReplayState || !Data.IsStorageEnabled
            || Data.IsStorageOpen == open)
            return false;
        board.TryToggleStorage();
        Dump.Append("visual_fixes.jsonl", JsonConvert.SerializeObject(new
        {
            t = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(), fix = open ? "stash_opened" : "stash_closed",
            page = Data.CurrentState?.StateName.ToString(), by_command = command, now_open = Data.IsStorageOpen,
        }));
        return Data.IsStorageOpen == open;
    }

    private static float _settledSince = -1f;
    private static string? _page, _written;
    private static long _pageSinceMs, _changedMs;

    /// <summary>
    /// Called every 0.1 s: since when the board has been at rest. settled.json says so to the bot
    /// (for its human pacing: it starts to "think" once the screen is still), rewritten whenever the
    /// board starts or stops moving or the page changes: settled, since (Unix ms of that change),
    /// why (what is still moving), page and page_since; every version also goes to settled.jsonl.
    /// </summary>
    internal static void Track()
    {
        var busy = BoardBusy();
        if (busy == null)
        {
            if (_settledSince < 0)
                _settledSince = UnityEngine.Time.unscaledTime;
        }
        else
            _settledSince = -1f;
        if (!Events.InRun)
            return;
        var nowMs = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
        var run = Data.Run;
        var page = $"{Data.CurrentState?.StateName}/{AppState.CurrentState?.GetType().Name}/{run?.Day}/{run?.Hour}/{Data.CurrentState?.CurrentEncounterId}";
        if (page != _page)
            (_page, _pageSinceMs) = (page, nowMs);
        var key = $"{busy == null}|{busy}|{page}";
        if (key == _written)
            return;
        if (_written == null || _written.Split('|')[0] != (busy == null).ToString())
            _changedMs = nowMs;
        _written = key;
        var path = Path.Combine(StateDumpPlugin.OutDir, "settled.json");
        var line = JsonConvert.SerializeObject(new
        {
            t = nowMs, settled = busy == null, since = _changedMs, why = busy, page, page_since = _pageSinceMs,
        });
        Dump.Append("settled.jsonl", line);
        File.WriteAllText(path + ".tmp", line);
        if (File.Exists(path))
            File.Replace(path + ".tmp", path, null);
        else
            File.Move(path + ".tmp", path);
    }

    /// <summary>Why a move should wait, or null when the board has been at rest for 0.3 s.</summary>
    internal static string? Busy()
    {
        var busy = BoardBusy();
        if (busy != null)
            return busy;
        return _settledSince < 0 || UnityEngine.Time.unscaledTime - _settledSince < 0.3f ? "settling" : null;
    }

    private static string? BoardBusy()
    {
        if (Data.Run == null)
            return null;
        // After a fight the post-fight screen takes only its Continue, once its input block ends.
        if (AppState.CurrentState is ReplayState)
            return AppState.BlockInput ? "input blocked" : null;
        var board = Singleton<BoardManager>.Instance;
        if (board == null || !board.isActiveAndEnabled)
            return null;
        if (!board.AllowInteraction)
        {
            var why = new List<string>();
            if (AppState.IsWaitingForServerResponse) why.Add("server");
            if (board.IsUpdatingBoard) why.Add("updating board");
            if (board.IsRevealing || board.HasCardsToReveal()) why.Add("revealing");
            if (board.StorageMoving) why.Add("stash moving");
            if (board.DialogOpen) why.Add("dialog");
            if (AppState.BlockInput) why.Add("input blocked");
            if (AppState.SimHandlersProcessing) why.Add("playing events");
            if (CardController.IsAnyCardDragging) why.Add("dragging");
            if (Data.TransitionIn?.IsProcessing == true || Data.TransitionOut?.IsProcessing == true) why.Add("transition");
            return "board busy" + (why.Count > 0 ? ": " + string.Join(", ", why) : "");
        }
        foreach (var controller in Data.CardAndSkillLookup.CardControllerDictionary.Values)
            if (controller is ItemController item && item.isActiveAndEnabled && item.IsCardVisible && Moving(item) && !item.IsHovering)
                return "card moving";
        return null;
    }

    private static bool Moving(CardController controller) =>
        MoveSequence?.GetValue(controller) is DG.Tweening.Sequence move
        && DG.Tweening.TweenExtensions.IsActive(move) && DG.Tweening.TweenExtensions.IsPlaying(move);

    // Per card: since when it has looked wrong (repaired once it stayed wrong for 2 s of rest).
    private static readonly Dictionary<CardController, (string what, float since)> Suspects = new();
    private static readonly HashSet<string> FaceUpChecked = new();
    private static float _tooltipSince = -1f;

    /// <summary>
    /// Every 0.5 s while a bot plays: once the board has been at rest for a moment, every card view
    /// should be where its card is, face up and visible. A hand card switched off is switched on (that
    /// one also for a person: nothing a player does leaves a board card off); a card lifted by a stale
    /// hover, left off its socket, or showing its back is put right; a tooltip nobody asked for is closed.
    /// </summary>
    internal static void Audit()
    {
        if (!Events.InRun)
        {
            Suspects.Clear();
            return;
        }
        var page = Data.CurrentState?.StateName.ToString();
        var calm = page is "Choice" or "Encounter" or "Loot" or "LevelUp" && !(AppState.CurrentState is ReplayState)
                   && _settledSince >= 0 && UnityEngine.Time.unscaledTime - _settledSince >= 1f;
        var now = UnityEngine.Time.unscaledTime;
        var seen = new HashSet<CardController>();
        foreach (var controller in Data.CardAndSkillLookup.CardControllerDictionary.Values.ToList())
        {
            if (controller is not ItemController item || item.CardData == null)
                continue;
            var what = calm ? Wrong(item) : null;
            if (what == null || (what != "hidden_hand_card" && !Autoplay.On))
                continue;
            seen.Add(item);
            if (!Suspects.TryGetValue(item, out var s) || s.what != what)
                Suspects[item] = (what, now);
            else if (now - s.since >= 2f)
            {
                Repair(item, what);
                Suspects.Remove(item);
                seen.Remove(item);
            }
        }
        foreach (var gone in Suspects.Keys.Where(k => !seen.Contains(k)).ToList())
            Suspects.Remove(gone);
        // A tooltip open with no card hovered: left over from a hover the pointer no longer makes.
        // (IsPrimaryTooltipDisplayed only says its node is registered, not that it is on screen.)
        var tooltips = Data.TooltipParentComponent;
        if (Autoplay.On && tooltips != null && TooltipModels(tooltips).Any(m => m.SpawnedNodeSequenceComponent is { IsActivated: true, IsCompleted: false })
            && !tooltips.HasAnyLockedTooltipControllers()
            && !Data.CardAndSkillLookup.CardControllerDictionary.Values.Any(c => c != null && c.IsHovering))
        {
            if (_tooltipSince < 0)
                _tooltipSince = now;
            else if (now - _tooltipSince >= 2f)
            {
                tooltips.HideCardTooltipController();
                tooltips.HideAuxiliaryTooltipController();
                Fixed("stray_tooltip", null);
                _tooltipSince = -1f;
            }
        }
        else
            _tooltipSince = -1f;
    }

    /// <summary>What is wrong with a card view at rest, or null.</summary>
    private static string? Wrong(ItemController item)
    {
        var card = item.CardData;
        var mine = ReferenceEquals(card.Owner, Data.Run?.Player);
        if (mine && card.Section == EInventorySection.Hand && !item.gameObject.activeSelf)
            return "hidden_hand_card";
        if (!item.isActiveAndEnabled || item.IsDragging || item.IsPurchasedFromClick)
            return null;
        if (item.IsHovering)
            return "hover";
        var onBoard = mine ? card.Section == EInventorySection.Hand || (card.Section == EInventorySection.Stash && Data.IsStorageOpen)
                           : card.Owner == null && card.Section == null && item.boardSection.ToString() == "Opponent";
        if (!onBoard || !item.IsCardVisible || Moving(item))
            return null;
        if (UnityEngine.Vector3.Distance(item.transform.localPosition, item.GetDestinationOffset()) > 0.05f
            || Math.Abs(item.transform.localScale.x - item.scaleDestination.x) > 0.05f * Math.Abs(item.scaleDestination.x))
            return "off_socket";
        if (FaceDown(item))
            return "face_down";
        return null;
    }

    private static bool FaceDown(CardController controller)
    {
        var animator = controller.Animator;
        if (animator == null || !animator.isActiveAndEnabled || animator.runtimeAnimatorController == null)
            return false;
        var key = animator.runtimeAnimatorController.name;
        if (!FaceUpChecked.Contains(key))
        {
            if (!animator.parameters.Any(p => p.name == AnimationParameterDefinitions.CardFaceUpParam && p.type == UnityEngine.AnimatorControllerParameterType.Bool))
                return false;
            FaceUpChecked.Add(key);
        }
        return !animator.GetBool(AnimationParameterDefinitions.CardFaceUpParam);
    }

    private static void Repair(ItemController item, string what)
    {
        switch (what)
        {
            case "hidden_hand_card":
                item.gameObject.SetActive(true);
                if (!item.IsCardVisible)
                    item.ShowCard(true);
                item.Move();
                break;
            case "hover":
                item.TriggerUnhover();
                item.ResetPosition();
                item.Move();
                break;
            case "off_socket":
                item.Move();
                break;
            case "face_down":
                item.Animator.SetBool(AnimationParameterDefinitions.CardFaceUpParam, true);
                break;
        }
        Fixed(what, item);
    }

    private static void Fixed(string what, CardController? card) =>
        Dump.Append("visual_fixes.jsonl", JsonConvert.SerializeObject(new
        {
            t = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(), fix = what,
            page = Data.CurrentState?.StateName.ToString(), app_state = AppState.CurrentState?.GetType().Name,
            card = card?.CardData?.Template?.InternalName, id = card?.CardData?.InstanceId.ToString(),
            section = card?.CardData?.Section?.ToString(), socket = card?.CardData?.LeftSocketId?.ToString(),
            by_command = Actions.FromCommand,
        }));

    // Hint bubbles ("7 Wins gets you a Silver Victory.") stay until the player clicks; a bot never does.
    private static readonly Dictionary<object, float> HintSince = new(new SameObject());
    private static readonly FieldInfo?[] TooltipFields = new[] { "_cardTooltipDataModel", "_secondaryCardTooltipDataModel", "_auxiliaryTooltipDataModel" }
        .Select(name => AccessTools.Field(typeof(TheBazaar.UI.Tooltips.TooltipParentComponent), name)).ToArray();

    /// <summary>The node sequences the card and button tooltips run on (the hint framework draws them too).</summary>
    private static IEnumerable<TheBazaar.SequenceFramework.NodeSequenceDataModel> TooltipModels(TheBazaar.UI.Tooltips.TooltipParentComponent tooltips) =>
        TooltipFields.Select(f => f?.GetValue(tooltips) as TheBazaar.SequenceFramework.NodeSequenceDataModel).Where(m => m != null)!;

    /// <summary>
    /// Every 0.5 s while a bot plays: a hint bubble (a node of the game's hint framework that shows
    /// text; not a tooltip, a transition or a menu, which run on the same framework) is closed after
    /// 5 s on screen, the way the click that a player gives it would: its node completes and the game
    /// records it as seen.
    /// </summary>
    internal static void Hints()
    {
        if (!Autoplay.On)
        {
            HintSince.Clear();
            return;
        }
        var processor = Data.SequenceProcessor;
        if (processor == null)
            return;
        var tooltips = Data.TooltipParentComponent == null ? new HashSet<object>(new SameObject())
            : new HashSet<object>(TooltipModels(Data.TooltipParentComponent), new SameObject());
        var nodes = processor.NodeSequenceDataModels
            .Concat(processor.ParentSequences.SelectMany(p => p.NodeSequenceContainers ?? Array.Empty<TheBazaar.SequenceFramework.ParentSequenceDataModel.NodeSequenceContainer>())
                .Select(c => c?.NodeSequenceDataModel))
            .Where(n => n != null && !tooltips.Contains(n)).Distinct().ToList();
        var now = UnityEngine.Time.unscaledTime;
        var live = new HashSet<object>(new SameObject());
        foreach (var node in nodes)
        {
            var spawned = node!.SpawnedNodeSequenceComponent;
            if (spawned == null || spawned.IsCompleted || !spawned.IsActivated || (spawned.Text == null && spawned.DynamicText == null))
                continue;
            live.Add(node);
            if (!HintSince.TryGetValue(node, out var since))
            {
                HintSince[node] = now;
                continue;
            }
            if (now - since < 5f)
                continue;
            var conditions = node.ConditionsThatCauseCompletion ?? new List<TheBazaar.SequenceFramework.Condition>();
            var text = string.Join(" / ", spawned.GetComponentsInChildren<TMPro.TMP_Text>(false)
                .Select(t => t.text?.Trim()).Where(t => !string.IsNullOrEmpty(t)));
            spawned.NodeSequence.Completed();
            HintSince.Remove(node);
            Dump.Append("visual_fixes.jsonl", JsonConvert.SerializeObject(new
            {
                t = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(), fix = "hint_closed", hint = node.name, text,
                closes_on = conditions.Select(c => c?.GetType().Name).ToList(), shown_s = Math.Round(now - since, 1),
                page = Data.CurrentState?.StateName.ToString(),
            }));
        }
        foreach (var gone in HintSince.Keys.Where(k => !live.Contains(k)).ToList())
            HintSince.Remove(gone);
    }

    private sealed class SameObject : IEqualityComparer<object>
    {
        public new bool Equals(object x, object y) => ReferenceEquals(x, y);
        public int GetHashCode(object o) => System.Runtime.CompilerServices.RuntimeHelpers.GetHashCode(o);
    }
}

/// <summary>
/// capture.flag in the state folder: labelled screenshots for a card recogniser (reading cards
/// off other people's videos). Each frame goes to shots/NNNNNN.jpg with shots/NNNNNN.json: the
/// page, and every card on screen with its box in screenshot pixels (top-left origin) and what it
/// is (instance and template id, tier, size, type, enchantment, owner, section, socket). A frame
/// is taken when the cards on screen have held still for one poll and differ from the last frame
/// taken, and every 4 s in a fight; never within 4 s of a page change, the versus splash before a
/// PvP or the new-day banner, which cover the boards. Only cards settled in their sockets are
/// labelled (a bought card flying in is drawn away from its collider). A box is the card's
/// collider projected through the camera that draws it, in the same frame as the screenshot.
/// Off unless the flag exists.
/// </summary>
internal static class Capture
{
    internal static bool On;
    private static string? _lastStable, _lastTaken, _page;
    private static float _lastShot, _pageSince, _lastBlockedNote;
    private static long _count;
    private static bool _pending;

    internal static void Poll(UnityEngine.MonoBehaviour host)
    {
        On = File.Exists(Path.Combine(StateDumpPlugin.OutDir, "capture.flag"));
        if (_pending || !On || Data.Run == null)
            return;
        try
        {
            var now = UnityEngine.Time.unscaledTime;
            var page = Data.CurrentState?.StateName.ToString() + "/" + AppState.CurrentState?.GetType().Name;
            if (page != _page)
            {
                _page = page;
                _pageSince = now;
            }
            // The versus splash before a PvP, the new-day banner and dialogs (an error with an OK
            // button, say) cover the boards.
            var cover = SearchOpponentTransition.IsInTransition ? "versus splash"
                : UnityEngine.Object.FindObjectsByType<NewDayTransitionController>(UnityEngine.FindObjectsSortMode.None).Any(t => t.IsActive)
                    ? "new day" : DialogOpen();
            if (cover != null)
            {
                _pageSince = now;
                Note(now, page, new[] { cover });
            }
            if (now - _pageSince < 4f)
                return;
            var cards = Visible();
            // Every card on screen must be at rest: one still moving can cover the others.
            if (cards.Count == 0)
                return;
            if (cards.Any(c => !c.Settled))
            {
                Note(now, page, cards.Where(c => !c.Settled).Select(c => $"{c.Card.Template?.InternalName} {c.Flags}"));
                return;
            }
            var signature = Signature(cards);
            var stable = signature == _lastStable;
            _lastStable = signature;
            var fight = Data.CurrentState?.StateName.ToString() is "Combat" or "PVPCombat";
            if ((stable && signature != _lastTaken) || (fight && now - _lastShot >= 4f))
            {
                _pending = true;
                host.StartCoroutine(Shoot());
            }
        }
        catch (Exception e)
        {
            StateDumpPlugin.Log.LogError($"capture poll failed: {e.Message}");
        }
    }

    private static System.Collections.IEnumerator Shoot()
    {
        yield return new UnityEngine.WaitForEndOfFrame();
        try
        {
            var cards = Visible();
            if (cards.Any(c => !c.Settled))
                yield break;
            var texture = UnityEngine.ScreenCapture.CaptureScreenshotAsTexture();
            var jpg = UnityEngine.ImageConversion.EncodeToJPG(texture, 88);
            var (width, height) = (texture.width, texture.height);
            UnityEngine.Object.Destroy(texture);
            var dir = Path.Combine(StateDumpPlugin.OutDir, "shots");
            Directory.CreateDirectory(dir);
            var name = $"{++_count:D6}";
            File.WriteAllBytes(Path.Combine(dir, name + ".jpg"), jpg);
            // Screen pixels may differ from the capture on a scaled display: boxes are given in capture pixels.
            var sx = width / (float)UnityEngine.Screen.width;
            var sy = height / (float)UnityEngine.Screen.height;
            var run = Data.Run;
            File.WriteAllText(Path.Combine(dir, name + ".json"), JsonConvert.SerializeObject(new
            {
                t = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(),
                width, height,
                page = Data.CurrentState?.StateName.ToString(),
                app_state = AppState.CurrentState?.GetType().Name,
                day = run?.Day, hour = run?.Hour, hero = run?.Player?.Hero.ToString(),
                cards = cards.Select(c => new
                {
                    box = new[] { (int)(c.X0 * sx), (int)((UnityEngine.Screen.height - c.Y1) * sy),
                                  (int)(c.X1 * sx), (int)((UnityEngine.Screen.height - c.Y0) * sy) },
                    id = c.Card.InstanceId.ToString(),
                    template = c.Card.TemplateId,
                    name = c.Card.Template?.InternalName,
                    type = c.Card.Type.ToString(),
                    size = c.Card.Size.ToString(),
                    tier = c.Card.Tier.ToString(),
                    enchant = Enchant(c.Card),
                    owner = run == null || c.Card.Owner == null ? null
                        : ReferenceEquals(c.Card.Owner, run.Player) ? "player"
                        : ReferenceEquals(c.Card.Owner, run.Opponent) ? "opponent" : "other",
                    section = c.Card.Section?.ToString(),
                    socket = c.Card.LeftSocketId?.ToString(),
                    hovering = c.Hovering,
                }),
            }));
            _lastTaken = Signature(cards);
            _lastShot = UnityEngine.Time.unscaledTime;
        }
        catch (Exception e)
        {
            StateDumpPlugin.Log.LogError($"capture failed: {e.Message}");
        }
        finally
        {
            _pending = false;
        }
    }

    private static readonly FieldInfo? MoveSequence = AccessTools.Field(typeof(CardController), "MoveSequence");

    private sealed class Seen
    {
        public Seen(Card card, float x0, float y0, float x1, float y1, bool hovering)
            => (Card, X0, Y0, X1, Y1, Hovering) = (card, x0, y0, x1, y1, hovering);
        public Card Card { get; }
        public float X0 { get; }
        public float Y0 { get; }
        public float X1 { get; }
        public float Y1 { get; }
        public bool Hovering { get; }
        public bool Settled { get; set; }
        public string Flags { get; set; } = "";
    }

    /// <summary>Cards drawn on screen now, each with its box in screen pixels (bottom-left origin).</summary>
    private static List<Seen> Visible()
    {
        var seen = new List<Seen>();
        var (w, h) = (UnityEngine.Screen.width, UnityEngine.Screen.height);
        foreach (var controller in UnityEngine.Object.FindObjectsByType<CardController>(UnityEngine.FindObjectsSortMode.None))
        {
            if (!controller.isActiveAndEnabled || controller.CardData == null || !controller.IsCardVisible)
                continue;
            // A card flying in, flipping face up, popping when it fires or moving between
            // sections is drawn away from its collider (or shows its back).
            var rig = controller.Rig;
            var turned = rig == null ? 0f : UnityEngine.Quaternion.Angle(rig.localRotation, UnityEngine.Quaternion.identity);
            var scaled = rig == null ? 1f : rig.localScale.x;
            var moving = MoveSequence?.GetValue(controller) is DG.Tweening.Sequence move
                         && DG.Tweening.TweenExtensions.IsActive(move) && DG.Tweening.TweenExtensions.IsPlaying(move);
            // PositionedInSocket compares with Mathf.Epsilon; a card at rest drifts by a hair.
            var inSocket = UnityEngine.Vector3.Distance(controller.transform.localPosition, controller.GetDestinationOffset()) < 0.01f;
            var settled = controller.IsCardIdle() && inSocket && !moving && !controller.IsHovering
                          && turned < 5f && Math.Abs(scaled - 1f) < 0.05f;
            var box = controller.BoxCollider ?? controller.GetComponentInChildren<UnityEngine.BoxCollider>(true);
            var camera = CameraFor(controller.gameObject);
            if (box == null || camera == null)
                continue;
            float x0 = float.MaxValue, y0 = float.MaxValue, x1 = float.MinValue, y1 = float.MinValue;
            var behind = false;
            var half = box.size * 0.5f;
            for (var corner = 0; corner < 8; corner++)
            {
                var local = box.center + new UnityEngine.Vector3(
                    (corner & 1) == 0 ? -half.x : half.x, (corner & 2) == 0 ? -half.y : half.y, (corner & 4) == 0 ? -half.z : half.z);
                var point = camera.WorldToScreenPoint(box.transform.TransformPoint(local));
                if (point.z <= 0) { behind = true; break; }
                x0 = Math.Min(x0, point.x); y0 = Math.Min(y0, point.y);
                x1 = Math.Max(x1, point.x); y1 = Math.Max(y1, point.y);
            }
            if (behind || x1 <= 0 || y1 <= 0 || x0 >= w || y0 >= h || x1 - x0 < 8 || y1 - y0 < 8)
                continue;
            seen.Add(new Seen(controller.CardData, Math.Max(0, x0), Math.Max(0, y0), Math.Min(w, x1), Math.Min(h, y1),
                              controller.IsHovering)
            {
                Settled = settled,
                Flags = $"idle={controller.IsCardIdle()} socket={inSocket} hover={controller.IsHovering} moving={moving} turned={turned:F0} scale={scaled:F2}",
            });
        }
        return seen;
    }

    /// <summary>The enabled camera whose culling mask includes the object's layer, nearest the top.</summary>
    private static UnityEngine.Camera? CameraFor(UnityEngine.GameObject go)
    {
        UnityEngine.Camera? best = null;
        foreach (var camera in UnityEngine.Camera.allCameras)
            if (camera.isActiveAndEnabled && (camera.cullingMask & (1 << go.layer)) != 0 && (best == null || camera.depth > best.depth))
                best = camera;
        return best ?? UnityEngine.Camera.main;
    }

    /// <summary>What covers the boards, if anything: a board dialog, the generic popup errors use
    /// ("Action Failed"), or settings.</summary>
    private static string? DialogOpen()
    {
        var board = UnityEngine.Object.FindAnyObjectByType<BoardManager>();
        if (board != null && board.DialogOpen)
            return "board dialog";
        var popups = TheBazaar.AppFramework.Services.Get<PopupManager>();
        if (popups?.Generic != null && popups.Generic.gameObject.activeInHierarchy)
            return "generic popup";
        return popups != null && popups.IsSettingsOpen ? "settings" : null;
    }

    /// <summary>Why no frame was taken, at most every 10 s (capture_blocked.jsonl).</summary>
    private static void Note(float now, string page, IEnumerable<string> why)
    {
        if (now - _lastBlockedNote < 10f)
            return;
        _lastBlockedNote = now;
        Dump.Append("capture_blocked.jsonl", JsonConvert.SerializeObject(new { page, blocked = why }));
    }

    private static string Signature(List<Seen> cards) => string.Join("|", cards
        .OrderBy(c => c.Card.InstanceId.ToString(), StringComparer.Ordinal)
        .Select(c => $"{c.Card.InstanceId}:{(int)(c.X0 / 6)},{(int)(c.Y0 / 6)},{(int)(c.X1 / 6)},{(int)(c.Y1 / 6)}"));

    private static string? Enchant(Card card)
    {
        try { return card.GetEnchantment()?.ToString(); }
        catch (Exception) { return null; }
    }
}

/// <summary>
/// Commands from cmd/*.json, run through the same Cmd calls the game's UI makes, so the
/// server answer is processed and drawn exactly as if the player had clicked. One command
/// at a time: while Cmd is still waiting on the server, the next one stays in the folder.
/// A move also waits until the board is at rest (Visuals.Busy: what the game itself requires
/// before it lets a player drag or click), at most MaxHold, so it never lands mid-animation.
/// </summary>
internal static class Commands
{
    private static readonly FieldInfo? Busy = AccessTools.Field(typeof(Cmd), "_isProcessing");
    /// <summary>Longest a move waits for the board to come to rest; after that it is run anyway.</summary>
    private const float MaxHold = 15f;
    private static string? _holding, _holdReason, _stashTried;
    private static float _holdSince;

    internal static void Poll()
    {
        Dump.Guard("track", Visuals.Track);
        var dir = Path.Combine(StateDumpPlugin.OutDir, "cmd");
        var next = Directory.GetFiles(dir, "*.json").OrderBy(f => f, StringComparer.Ordinal).FirstOrDefault();
        if (next == null)
            return;
        string id = Path.GetFileNameWithoutExtension(next);
        string op = "?";
        try
        {
            var command = JObject.Parse(File.ReadAllText(next));
            op = (string?)command["op"] ?? "?";
            if (op is "click_text" or "ui_list" or "hero_list" or "select_hero" or "canvas_list" or "overlay_dump" or "place_all")
            {
                // Menus work without a run, so these never wait for the network client.
                File.Delete(next);
                Run(null, op, command);
                Result(id, op, "sent", null);
                return;
            }
            var cmd = Cmd.GetInstance();
            if (cmd == null || (Busy != null && (bool)Busy.GetValue(cmd)))
            {
                // Wait for the server round trip in flight; give up on a command nobody can run.
                if (DateTime.UtcNow - File.GetLastWriteTimeUtc(next) < TimeSpan.FromSeconds(30))
                    return;
                throw new InvalidOperationException(cmd == null ? "no run session" : "client still busy");
            }
            var now = UnityEngine.Time.unscaledTime;
            if (_holding != id)
                (_holding, _holdSince, _holdReason) = (id, now, null);
            var busy = Visuals.Busy();
            // A player opens the stash to move a card in or out of it, and closes it to see the shop or
            // the encounters again.
            // Once per command, when the board is at rest, the stash is opened or closed first the way
            // a click on the chest does; the command then waits for the stash to stop moving.
            if (busy == null && _stashTried != id && Visuals.StashWanted(op, command) is bool want && want != Data.IsStorageOpen)
            {
                _stashTried = id;
                if (Visuals.ToggleStash(want, id))
                {
                    _holdReason = want ? "opening stash" : "closing stash";
                    return;
                }
            }
            if (busy != null && now - _holdSince < MaxHold)
            {
                _holdReason = busy;
                return;
            }
            var waited = (int)((now - _holdSince) * 1000);
            File.Delete(next);
            Actions.FromCommand = id;
            try { Run(cmd, op, command); }
            finally { Actions.FromCommand = null; }
            Result(id, op, "sent", null, waited, busy ?? _holdReason, busy == null);
        }
        catch (Exception e)
        {
            if (File.Exists(next))
                File.Delete(next);
            Result(id, op, "error", e.Message);
        }
    }

    private static void Run(Cmd? cmd, string op, JObject c)
    {
        string? target = (string?)c["id"];
        switch (op)
        {
            // The AppState commands are what the UI calls: they check the move is allowed in this
            // state, do the local part (leaving a finished fight is client-only), then call Cmd.
            case "select_encounter":
                State().SelectEncounterCommand(Instance(target));
                break;
            case "select_item":
                State().BuyItemCommand(Item(target), Sockets(c), Section(c));
                break;
            case "move":
                State().MoveCardCommand(Item(target), Sockets(c), Section(c));
                break;
            case "select_skill":
                State().SelectSkillCommand(Data.GetCard(target ?? "") as SkillCard
                    ?? throw new ArgumentException($"{target} is not a skill on the table"));
                break;
            case "sell":
                State().SellCardCommand(Item(target));
                break;
            case "reroll":
                if (!State().RerollCommand())
                    throw new InvalidOperationException("reroll refused");
                break;
            case "exit":
                // After a fight the client sits in ReplayState holding the post-fight update;
                // its Continue plays that update locally instead of asking the server.
                if (AppState.CurrentState is ReplayState replay)
                    replay.Exit();
                else
                    State().ExitStateCommand();
                break;
            case "pedestal":
                State().CommitToPedestalCommand(Instance(target));
                break;
            case "click_text":
                Ui.Click((string?)c["text"] ?? "", (int?)c["index"] ?? 0);
                break;
            case "ui_list":
                Ui.List();
                break;
            case "hero_list":
                Ui.Heroes();
                break;
            case "canvas_list":
                Ui.Canvases();
                break;
            case "select_hero":
                Ui.SelectHero((string?)c["hero"] ?? "");
                break;
            default:
                throw new ArgumentException($"unknown op {op}");
        }
    }

    private static AppState State() =>
        AppState.CurrentState ?? throw new InvalidOperationException("no app state");

    private static InstanceId Instance(string? id) =>
        Data.ContainsCard(id ?? "") ? InstanceId.TryParse(id) : throw new ArgumentException($"no card {id}");

    private static ItemCard Item(string? id) =>
        Data.GetCard(id ?? "") as ItemCard ?? throw new ArgumentException($"{id} is not an item on the table");

    private static List<EContainerSocketId> Sockets(JObject c) =>
        (c["sockets"] as JArray ?? throw new ArgumentException("sockets missing"))
        .Select(s => (EContainerSocketId)(int)s).ToList();

    private static EInventorySection Section(JObject c) =>
        (string?)c["section"] == "Stash" ? EInventorySection.Stash : EInventorySection.Hand;

    /// <summary>waited_ms: how long the command was held for the board to come to rest; waited_for:
    /// what was still going on; settled false: run anyway after MaxHold.</summary>
    private static void Result(string id, string op, string status, string? error,
                               int? waited = null, string? waitedFor = null, bool? settled = null) =>
        Dump.Append("results.jsonl", JsonConvert.SerializeObject(new
        {
            t = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(), id, op, status, error,
            waited_ms = waited, waited_for = waitedFor, settled,
        }, new JsonSerializerSettings { NullValueHandling = NullValueHandling.Ignore }));
}

internal static class Dump
{
    private static readonly JsonSerializerSettings Json = new()
    {
        ReferenceLoopHandling = ReferenceLoopHandling.Ignore,
        NullValueHandling = NullValueHandling.Ignore,
        Converters = { new StringEnumConverter() },
    };

    private static long _seq;
    private static string? _lastBody;
    private static readonly HashSet<string> ReportedErrors = new();

    internal static void Write(string source) => Guard("snapshot", () =>
        WriteSnapshot(DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(), ++_seq, source,
            JsonConvert.SerializeObject(Body(), Json)));

    internal static long Seq => _seq;

    internal static void Message(object message) => Guard("message", () =>
    {
        Actions.Answer(message);
        Append("messages.jsonl", JsonConvert.SerializeObject(new
        {
            t = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(),
            after_seq = _seq,
            type = message?.GetType().Name,
            data = message,
        }, Json));
    });

    internal static void Poll() => Guard("poll", () =>
    {
        if (Data.Run == null || Data.Entities.Count == 0)
            return;  // the main menu and loading screens keep last run's empty shell
        var body = JsonConvert.SerializeObject(Body(), Json);
        if (body != _lastBody)
            WriteSnapshot(DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(), ++_seq, "poll", body);
    });

    private static void WriteSnapshot(long now, long seq, string source, string body)
    {
        _lastBody = body;
        var line = $"{{\"t\":{now},\"seq\":{seq},\"source\":\"{source}\"," + body.Substring(1);
        Append("states.jsonl", line);
        var path = Path.Combine(StateDumpPlugin.OutDir, "state.json");
        var tmp = path + ".tmp";
        File.WriteAllText(tmp, line);
        if (File.Exists(path))
            File.Replace(tmp, path, null);
        else
            File.Move(tmp, path);
    }

    private static Dictionary<string, object?> Body()
    {
        var run = Data.Run;
        var state = Data.CurrentState;
        return new Dictionary<string, object?>
        {
            ["app_state"] = AppState.CurrentState?.GetType().Name,
            ["run"] = run == null ? null : new Dictionary<string, object?>
            {
                ["day"] = run.Day,
                ["hour"] = run.Hour,
                ["victories"] = run.Victories,
                ["losses"] = run.Losses,
                ["play_mode"] = run.PlayMode.ToString(),
                ["game_mode_id"] = run.GameModeId,
            },
            ["state"] = state == null ? null : new Dictionary<string, object?>
            {
                ["name"] = state.StateName.ToString(),
                ["encounter_id"] = state.CurrentEncounterId,
                ["reroll_cost"] = state.RerollCost,
                ["rerolls_remaining"] = state.RerollsRemaining,
                ["selection"] = state.SelectionSet,
            },
            ["player"] = PlayerFacts(run?.Player),
            ["opponent"] = PlayerFacts(run?.Opponent),
            ["cards"] = Remember(Data.Entities.Values.Select(card => CardFacts(card, run)).ToList()),
        };
    }

    /// <summary>Every card as last read, by instance id: what a sold card was once it is gone.</summary>
    internal static readonly Dictionary<string, Dictionary<string, object?>> LastCards = new();

    private static List<Dictionary<string, object?>> Remember(List<Dictionary<string, object?>> cards)
    {
        foreach (var card in cards)
            if (card["id"] is string id)
                LastCards[id] = card;
        return cards;
    }

    private static Dictionary<string, object?>? PlayerFacts(Player? player) =>
        player == null ? null : new Dictionary<string, object?>
        {
            ["hero"] = player.Hero.ToString(),
            ["attributes"] = player.Attributes?.ToDictionary(a => a.Key.ToString(), a => a.Value),
        };

    internal static Dictionary<string, object?> CardFacts(Card card, Run? run)
    {
        string? owner = null;
        if (run != null && card.Owner != null)
            owner = ReferenceEquals(card.Owner, run.Player) ? "player"
                : ReferenceEquals(card.Owner, run.Opponent) ? "opponent" : "other";
        string? enchant = null;
        try { enchant = card.GetEnchantment()?.ToString(); }
        catch (Exception) { /* cards without a template have no enchantment to read */ }
        return new Dictionary<string, object?>
        {
            ["id"] = card.InstanceId.ToString(),
            ["template"] = card.TemplateId,
            ["name"] = card.Template?.InternalName,
            ["type"] = card.Type.ToString(),
            ["size"] = card.Size.ToString(),
            ["tier"] = card.Tier.ToString(),
            ["owner"] = owner,
            ["section"] = card.Section?.ToString(),
            ["socket"] = card.LeftSocketId?.ToString(),
            ["state"] = card.State.ToString(),
            ["enchant"] = enchant,
            ["tags"] = card.Tags?.Select(t => t.ToString()).ToList(),
            ["attributes"] = card.Attributes?.ToDictionary(a => a.Key.ToString(), a => a.Value),
        };
    }

    internal static void Append(string file, string line) =>
        File.AppendAllText(Path.Combine(StateDumpPlugin.OutDir, file), line + "\n");

    // One bad update must never take the game down; each failure kind is logged once.
    internal static void Guard(string what, Action action)
    {
        try { action(); }
        catch (Exception e)
        {
            if (ReportedErrors.Add(what + e.GetType().Name))
                StateDumpPlugin.Log.LogError($"{what} failed: {e}");
        }
    }
}

/// <summary>
/// actions.jsonl: what the player did, read where the game sends it rather than guessed from how
/// the state changed. Every move the server hears about goes through one of Cmd's methods (the UI
/// reaches them through AppState, the pedestal also straight from ItemController), and a new run
/// through HttpGameClient.SendInitializeRun, so these hooks see every buy, take, sell, move,
/// reroll, choice, skill, pedestal, leave and abandon, by hand or by command. Each line has the
/// snapshot it was made from (seq), the cards it names as they stood, and whether Cmd dropped it
/// because another move was still waiting for the server. The first server message after it, or
/// a failed request, comes back as an "answer" line naming the action.
/// </summary>
internal static class Actions
{
    private static readonly FieldInfo? Busy = AccessTools.Field(typeof(Cmd), "_isProcessing");
    private static readonly string[] Moves =
    {
        "SelectItem", "SelectEncounter", "SendMoveItem", "SendSelectSkill", "SendReRollSelection",
        "SendExitCurrentState", "SendSellCard", "SendCommitToPedestal", "SendAbandonRun",
    };

    /// <summary>The cmd file being run, so its moves are told apart from the player's.</summary>
    internal static string? FromCommand;
    private static long _n;
    private static long? _waiting;
    private static string _waitingLabel = "";

    internal static void Patch(Harmony harmony)
    {
        foreach (var name in Moves)
            harmony.Patch(AccessTools.Method(typeof(Cmd), name), prefix: new HarmonyMethod(typeof(Actions), nameof(BeforeMove)));
        harmony.Patch(AccessTools.Method(typeof(Cmd).Assembly.GetType("Networking.HttpGameClient"), "SendInitializeRun"),
            prefix: new HarmonyMethod(typeof(Actions), nameof(BeforeNewRun)));
        harmony.Patch(AccessTools.Method(typeof(Cmd).Assembly.GetType("Networking.NetworkManager"), "HandleCommandFailure"),
            prefix: new HarmonyMethod(typeof(Actions), nameof(BeforeFailure)));
    }

    private static void BeforeMove(Cmd __instance, MethodBase __originalMethod, object[] __args) => Dump.Guard("action", () =>
    {
        var line = Context(__originalMethod.Name);
        bool dropped = Busy != null && (bool)Busy.GetValue(__instance);
        line["dropped"] = dropped;
        var cards = new List<Dictionary<string, object?>>();
        foreach (var arg in __args)
            switch (arg)
            {
                case Card card:
                    cards.Add(Dump.CardFacts(card, Data.Run));
                    break;
                case InstanceId id:
                    line["target"] = id.ToString();
                    // Selling takes the card off the table locally before the request goes out, so
                    // a sold card is only in the last snapshot read.
                    if (Data.ContainsCard(id.ToString()))
                        cards.Add(Dump.CardFacts(Data.GetCard(id.ToString()), Data.Run));
                    else if (Dump.LastCards.TryGetValue(id.ToString(), out var seen))
                        cards.Add(seen);
                    break;
                case List<EContainerSocketId> sockets:
                    line["sockets"] = sockets.Select(s => s.ToString()).ToList();
                    break;
                case EInventorySection section:
                    line["section"] = section.ToString();
                    break;
            }
        if (cards.Count > 0)
            line["card"] = cards[0];
        var label = Label(__originalMethod.Name, cards.Count > 0 ? cards[0] : null, line);
        if (dropped)
            Toast.Say($"⚠ 被游戏丢弃：{label}", "warn");
        else
            (_waiting, _waitingLabel) = ((long)line["n"]!, label);
        Dump.Append("actions.jsonl", JsonConvert.SerializeObject(line));
    });

    private static readonly Dictionary<string, string> Names = new()
    {
        ["SelectItem"] = "拿取／买", ["SelectEncounter"] = "选择", ["SendMoveItem"] = "挪位",
        ["SendSelectSkill"] = "拿技能", ["SendReRollSelection"] = "刷新", ["SendExitCurrentState"] = "离开",
        ["SendSellCard"] = "卖出", ["SendCommitToPedestal"] = "台座", ["SendAbandonRun"] = "放弃本局",
        ["InitializeRun"] = "开局／继续",
    };

    private static string Label(string op, Dictionary<string, object?>? card, Dictionary<string, object?> line)
    {
        var text = Names.TryGetValue(op, out var name) ? name : op;
        if (card != null)
            text += $" {card["name"]}（{card["tier"]}）";
        if (op == "SendSellCard" && card?["attributes"] is Dictionary<string, int> attributes
            && attributes.TryGetValue("SellPrice", out var price))
            text += $" +{price} 金";
        if (line.TryGetValue("sockets", out var sockets) && sockets is List<string> list)
            text += $" → {line["section"]} {string.Join(",", list.Select(x => x.Replace("Socket_", "")))}";
        return text;
    }

    private static void BeforeNewRun(object[] __args) => Dump.Guard("action", () =>
    {
        var line = Context("InitializeRun");
        line["args"] = __args.Select(a => a?.ToString()).ToList();
        (_waiting, _waitingLabel) = ((long)line["n"]!, $"开局／继续 {__args.ElementAtOrDefault(1)}");
        Events.Reset();
        Dump.Append("actions.jsonl", JsonConvert.SerializeObject(line));
    });

    internal static void Answer(object message)
    {
        if (_waiting is not long n)
            return;
        _waiting = null;
        // NetMessageError carries the server's refusal ("Item does not meet selection criteria.").
        string? error = message?.GetType().Name == "NetMessageError"
            ? (Traverse.Create(message).Property("Message").GetValue() ?? Traverse.Create(message).Field("Message").GetValue())?.ToString() ?? "error"
            : null;
        Dump.Append("actions.jsonl", JsonConvert.SerializeObject(new
        {
            t = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(), answer = n,
            message = message?.GetType().Name, ok = error == null, error,
        }));
        Toast.Say(error == null ? $"✓ {_waitingLabel}" : $"✗ {_waitingLabel}：{error}", error == null ? "ok" : "fail");
    }

    private static void BeforeFailure(Exception error) => Dump.Guard("action", () =>
    {
        if (_waiting is not long n)
            return;
        _waiting = null;
        Dump.Append("actions.jsonl", JsonConvert.SerializeObject(new
        {
            t = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(), answer = n,
            message = "failed", ok = false, error = error?.Message,
        }));
        Toast.Say($"✗ {_waitingLabel}：请求失败 {error?.Message}", "fail");
    });

    private static Dictionary<string, object?> Context(string op)
    {
        var run = Data.Run;
        return new Dictionary<string, object?>
        {
            ["t"] = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(),
            ["n"] = ++_n,
            ["seq"] = Dump.Seq,
            ["op"] = op,
            ["by"] = FromCommand == null ? "player" : "command",
            ["cmd"] = FromCommand,
            ["app_state"] = AppState.CurrentState?.GetType().Name,
            ["page"] = Data.CurrentState?.StateName.ToString(),
            ["day"] = run?.Day,
            ["hour"] = run?.Hour,
            ["gold"] = run?.Player?.Attributes != null && run.Player.Attributes.TryGetValue(EPlayerAttributeType.Gold, out var gold) ? gold : null,
        };
    }
}

/// <summary>toasts.jsonl: short lines for the panel in the top-right corner (toast.py).</summary>
internal static class Toast
{
    internal static void Say(string text, string kind) => Dump.Guard("toast", () =>
        Dump.Append("toasts.jsonl", JsonConvert.SerializeObject(new
        {
            t = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(), text, kind,
        })));
}

/// <summary>Toasts for what happens to the run between moves: a new page, a fight's result, a new day.</summary>
internal static class Events
{
    private static readonly Dictionary<string, string> Pages = new()
    {
        ["Choice"] = "选择本小时去哪", ["Encounter"] = "遭遇（商店／事件）", ["Combat"] = "野怪战",
        ["PVPCombat"] = "PvP 对战", ["Loot"] = "战利品", ["LevelUp"] = "升级奖励", ["Pedestal"] = "台座",
    };
    private static string? _page;
    private static uint? _day, _wins, _losses;

    /// <summary>A run is on the table: the main menu and loading screens keep last run's empty shell.</summary>
    internal static bool InRun => Data.Run != null && Data.Entities.Count > 0;

    /// <summary>A run was started or resumed: what it brings is where it stands, not news.</summary>
    internal static void Reset() => (_page, _day, _wins, _losses) = (null, null, null, null);

    internal static void Poll() => Dump.Guard("events", () =>
    {
        var run = Data.Run;
        if (run == null || !InRun)
        {
            Reset();
            return;
        }
        if (_day != null && run.Day == _day + 1)
            Toast.Say($"— 第 {run.Day} 天 —", "event");
        if (_wins != null && run.Victories + run.Losses == _wins + _losses + 1)
            Toast.Say(run.Victories > _wins ? $"战斗：胜（{run.Victories} 胜 {run.Losses} 负）"
                                            : $"战斗：负（{run.Victories} 胜 {run.Losses} 负）", "event");
        (_day, _wins, _losses) = (run.Day, run.Victories, run.Losses);
        var name = Data.CurrentState?.StateName.ToString();
        var encounter = Data.CurrentState?.CurrentEncounterId?.ToString();
        var page = $"{name}/{encounter}";
        if (name != null && page != _page)
        {
            _page = page;
            Toast.Say($"页面：{(Pages.TryGetValue(name, out var label) ? label : name)}（第 {run.Day} 天 {run.Hour} 时）", "event");
        }
    });
}

/// <summary>
/// helper.json next to the plugin (written by install_plugin.sh): where the toast panel and
/// ffmpeg are, and the video settings. Without it there are no toasts and no video.
/// </summary>
internal static class Helpers
{
    internal static string? Python, ToastScript, Ffmpeg;
    internal static bool VideoOn;
    internal static int VideoWidth = 1920, VideoFps = 20;
    internal static string VideoBitrate = "4M", VideoCodec = "hevc_videotoolbox -tag:v hvc1";
    private static Process? _toasts;

    internal static void Load(string pluginDir) => Dump.Guard("helpers", () =>
    {
        var path = Path.Combine(pluginDir, "helper.json");
        if (!File.Exists(path))
            return;
        var c = JObject.Parse(File.ReadAllText(path));
        Python = (string?)c["python"];
        ToastScript = (string?)c["toast"];
        Ffmpeg = (string?)c["ffmpeg"];
        VideoOn = (bool?)c["video"] ?? false;
        VideoWidth = (int?)c["video_width"] ?? VideoWidth;
        VideoFps = (int?)c["video_fps"] ?? VideoFps;
        VideoBitrate = (string?)c["video_bitrate"] ?? VideoBitrate;
        VideoCodec = (string?)c["video_codec"] ?? VideoCodec;
    });

    internal static void StartToasts() => Dump.Guard("toasts", () =>
    {
        if (Python == null || ToastScript == null || !File.Exists(Python) || !File.Exists(ToastScript))
            return;
        _toasts = Process.Start(new ProcessStartInfo(Python,
            $"\"{ToastScript}\" \"{StateDumpPlugin.OutDir}\" {Process.GetCurrentProcess().Id}")
        {
            UseShellExecute = false, CreateNoWindow = true,
        });
    });

    internal static void StopToasts()
    {
        try { if (_toasts is { HasExited: false }) _toasts.Kill(); }
        catch (Exception) { /* it also quits by itself once the game is gone */ }
    }
}

/// <summary>
/// video/: while a run is played by hand (no autoplay.flag, or video.flag too), the game's own frames go to ffmpeg,
/// one file per stretch of play: NAME.mp4, NAME.frames.csv (frame number, Unix ms when the game
/// drew it; the clock actions.jsonl uses) and NAME.json (size and rate). A frame is the whole
/// screen as the game drew it, its UI included, read back from the GPU without waiting on it;
/// frames the encoder cannot keep up with are dropped, never queued, and the csv says which
/// frames exist. Fragmented mp4, so a file stays readable if the game dies mid-run.
/// </summary>
internal static class Video
{
    private static Process? _ffmpeg;
    private static Thread? _writer;
    private static BlockingCollection<(byte[] data, long t)>? _queue;
    private static UnityEngine.RenderTexture? _full, _small;
    private static int _generation, _inFlight;
    private static float _next;
    private static long _dropped;
    private static string? _name;

    internal static System.Collections.IEnumerator Loop()
    {
        var endOfFrame = new UnityEngine.WaitForEndOfFrame();
        while (true)
        {
            yield return endOfFrame;
            Dump.Guard("video", Step);
        }
    }

    private static void Step()
    {
        var want = Helpers.VideoOn && Helpers.Ffmpeg != null && Events.InRun && ((!Autoplay.On && !Autoplay.NoAutoVideo) || Autoplay.Filmed);
        if (_ffmpeg != null && (!want || _full == null || _full.width != UnityEngine.Screen.width || _full.height != UnityEngine.Screen.height))
            Stop();
        if (!want)
            return;
        // A frame every 1/fps on average: a slot that falls between two drawn frames goes to the next.
        var now = UnityEngine.Time.unscaledTime;
        if (now < _next)
            return;
        _next = Math.Max(_next + 1f / Helpers.VideoFps, now - 0.1f);
        if (_ffmpeg == null)
            Start();
        if (_inFlight >= 3 || _queue!.Count >= 6)
        {
            _dropped++;
            return;
        }
        long t;
        UnityEngine.ScreenCapture.CaptureScreenshotIntoRenderTexture(_full);
        t = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
        Send(t);
    }


    private static void Send(long t)
    {
        UnityEngine.Graphics.Blit(_full, _small);
        var generation = _generation;
        var queue = _queue;
        _inFlight++;
        UnityEngine.Rendering.AsyncGPUReadback.Request(_small, 0, UnityEngine.TextureFormat.RGBA32, request =>
        {
            if (generation == _generation)
                _inFlight--;
            if (request.hasError || generation != _generation || queue.IsAddingCompleted)
                return;
            if (!queue.TryAdd((request.GetData<byte>().ToArray(), t)))
                _dropped++;
        });
    }

    private static void Start()
    {
        var (sw, sh) = (UnityEngine.Screen.width, UnityEngine.Screen.height);
        var w = Math.Min(Helpers.VideoWidth, sw) & ~1;
        var h = (int)Math.Round(sh * (double)w / sw) & ~1;
        _full = new UnityEngine.RenderTexture(sw, sh, 0, UnityEngine.RenderTextureFormat.ARGB32);
        _small = new UnityEngine.RenderTexture(w, h, 0, UnityEngine.RenderTextureFormat.ARGB32);
        var dir = Path.Combine(StateDumpPlugin.OutDir, "video");
        Directory.CreateDirectory(dir);
        _name = DateTime.Now.ToString("yyyyMMdd_HHmmss");
        var file = Path.Combine(dir, _name);
        File.WriteAllText(file + ".json", JsonConvert.SerializeObject(new
        {
            start = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(), width = w, height = h, screen = new[] { sw, sh },
            fps = Helpers.VideoFps, note = "frame times are in NAME.frames.csv (Unix ms, same clock as actions.jsonl)",
        }));
        _ffmpeg = Process.Start(new ProcessStartInfo(Helpers.Ffmpeg!,
            $"-hide_banner -loglevel error -f rawvideo -pix_fmt rgba -s {w}x{h} -framerate {Helpers.VideoFps} -i pipe:0 " +
            $"-c:v {Helpers.VideoCodec} -b:v {Helpers.VideoBitrate} -pix_fmt yuv420p " +
            $"-movflags +frag_keyframe+empty_moov+default_base_moof -y \"{file}.mp4\"")
        {
            UseShellExecute = false, RedirectStandardInput = true, CreateNoWindow = true,
        });
        var queue = _queue = new BlockingCollection<(byte[] data, long t)>(8);
        var stdin = _ffmpeg!.StandardInput.BaseStream;
        var frames = new StreamWriter(file + ".frames.csv") { AutoFlush = true };
        frames.WriteLine("frame,t_ms");
        _writer = new Thread(() =>
        {
            long index = 0;
            try
            {
                foreach (var (data, t) in queue.GetConsumingEnumerable())
                {
                    stdin.Write(data, 0, data.Length);
                    frames.WriteLine($"{index++},{t}");
                }
            }
            catch (Exception e) { StateDumpPlugin.Log.LogError($"video writer: {e.Message}"); }
            finally
            {
                frames.Dispose();
                try { stdin.Close(); } catch (Exception) { /* ffmpeg already gone */ }
            }
        }) { IsBackground = true, Name = "video writer" };
        _writer.Start();
        _dropped = 0;
        Toast.Say($"● 录像开始 {_name}（{w}×{h}，{Helpers.VideoFps} 帧/秒）", "event");
    }

    internal static void Stop()
    {
        if (_ffmpeg == null)
            return;
        _generation++;
        _inFlight = 0;
        _queue?.CompleteAdding();
        _writer?.Join(5000);
        try { _ffmpeg.WaitForExit(10000); } catch (Exception) { /* nothing left to wait for */ }
        _ffmpeg = null;
        _full?.Release();
        _small?.Release();
        _full = _small = null;
        Toast.Say($"■ 录像结束 {_name}（丢帧 {_dropped}）", "event");
    }
}

/// <summary>
/// Menu flow the server knows nothing about (Resume, Continue after a fight, starting a run)
/// only exists in the UI. These find a visible label and send its button the pointer events a
/// real click would, so no screen or window focus is needed.
/// </summary>
internal static class Ui
{
    private static IEnumerable<(TMPro.TMP_Text label, UnityEngine.GameObject? handler)> Labels() =>
        UnityEngine.Object.FindObjectsByType<TMPro.TMP_Text>(UnityEngine.FindObjectsSortMode.None)
            .Where(t => t.isActiveAndEnabled && !string.IsNullOrWhiteSpace(t.text))
            .Select(t => (t, (UnityEngine.GameObject?)UnityEngine.EventSystems.ExecuteEvents
                .GetEventHandler<UnityEngine.EventSystems.IPointerClickHandler>(t.gameObject)));

    internal static void Click(string text, int index)
    {
        var matches = Labels()
            .Where(l => l.handler != null && string.Equals(l.label.text.Trim(), text.Trim(), StringComparison.OrdinalIgnoreCase))
            .ToList();
        if (matches.Count <= index)
            throw new ArgumentException($"no clickable label \"{text}\" (found {matches.Count})");
        var target = matches[index].handler!;
        var pointer = new UnityEngine.EventSystems.PointerEventData(UnityEngine.EventSystems.EventSystem.current)
        {
            button = UnityEngine.EventSystems.PointerEventData.InputButton.Left,
            position = UnityEngine.RectTransformUtility.WorldToScreenPoint(null, target.transform.position),
        };
        UnityEngine.EventSystems.ExecuteEvents.Execute(target, pointer, UnityEngine.EventSystems.ExecuteEvents.pointerEnterHandler);
        UnityEngine.EventSystems.ExecuteEvents.Execute(target, pointer, UnityEngine.EventSystems.ExecuteEvents.pointerDownHandler);
        UnityEngine.EventSystems.ExecuteEvents.Execute(target, pointer, UnityEngine.EventSystems.ExecuteEvents.pointerUpHandler);
        UnityEngine.EventSystems.ExecuteEvents.Execute(target, pointer, UnityEngine.EventSystems.ExecuteEvents.pointerClickHandler);
    }

    /// <summary>ui.json: every visible label, and the object a click on it would reach.</summary>
    internal static void List()
    {
        var rows = Labels().Select(l => new
        {
            text = l.label.text.Trim(),
            clickable = l.handler != null,
            handler = l.handler == null ? null : Path(l.handler.transform),
        }).ToList();
        File.WriteAllText(System.IO.Path.Combine(StateDumpPlugin.OutDir, "ui.json"),
            JsonConvert.SerializeObject(rows, Formatting.Indented));
    }

    /// <summary>canvases.json: every camera and canvas, how it is drawn and which assemblies its
    /// scripts come from, to tell the game's own UI from other plugins' overlays.</summary>
    internal static void Canvases()
    {
        static IEnumerable<string> Assemblies(UnityEngine.GameObject go) => go.GetComponentsInChildren<UnityEngine.MonoBehaviour>(true)
            .Where(b => b != null).Select(b => b.GetType().Assembly.GetName().Name).Distinct();
        var cameras = UnityEngine.Camera.allCameras.Select(c => new
        {
            name = Path(c.transform), c.depth, mask = c.cullingMask, target = c.targetTexture?.name, c.enabled,
        });
        var canvases = UnityEngine.Object.FindObjectsByType<UnityEngine.Canvas>(UnityEngine.FindObjectsInactive.Exclude, UnityEngine.FindObjectsSortMode.None)
            .Where(c => c.isRootCanvas)
            .Select(c => new
            {
                path = Path(c.transform), mode = c.renderMode.ToString(), c.sortingOrder, c.enabled,
                camera = c.worldCamera == null ? null : Path(c.worldCamera.transform), layer = c.gameObject.layer,
                scripts = Assemblies(c.gameObject).ToList(),
            });
        var guiHosts = UnityEngine.Object.FindObjectsByType<UnityEngine.MonoBehaviour>(UnityEngine.FindObjectsSortMode.None)
            .Where(b => b != null && b.GetType().GetMethod("OnGUI", BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic) != null)
            .Select(b => $"{b.GetType().Assembly.GetName().Name}:{b.GetType().FullName} on {Path(b.transform)}");
        // Everything another plugin put on screen: its scripts' objects and the canvas that draws each.
        var foreign = UnityEngine.Object.FindObjectsByType<UnityEngine.MonoBehaviour>(UnityEngine.FindObjectsSortMode.None)
            .Where(m => m != null && m.GetType().Assembly.GetName().Name is not ("TheBazaarRuntime" or "UnityEngine.UI" or "Unity.TextMeshPro" or "LeTai.TrueShadow" or "FMODUnity" or "Unity.Timeline" or "BazaarStateDump" or "DOTween" or "Unity.VisualScripting.Core" or "Unity.RenderPipelines.Universal.Runtime" or "Unity.InputSystem" or "UnityEngine.CoreModule"))
            .Select(m => new
            {
                asm = m.GetType().Assembly.GetName().Name, type = m.GetType().Name, path = Path(m.transform),
                canvas = m.GetComponentInParent<UnityEngine.Canvas>() is { } c ? Path(c.transform) + (c.isRootCanvas ? "" : " (nested)") : null,
                active = m.isActiveAndEnabled,
            }).ToList();
        var shaders = new[] { "UI/Default", "Sprites/Default", "Universal Render Pipeline/Unlit", "Hidden/BlitCopy", "Hidden/Internal-GUITexture", "Hidden/Internal-GUITextureClip", "Hidden/Internal-GUITextureBlit", "Hidden/Universal Render Pipeline/Blit", "Hidden/Universal/CoreBlit", "UI/Unlit/Transparent", "Unlit/Transparent", "Legacy Shaders/Particles/Alpha Blended Premultiply", "Mobile/Particles/Alpha Blended", "TextMeshPro/Distance Field" }
            .ToDictionary(n => n, n => UnityEngine.Shader.Find(n) != null);
        File.WriteAllText(System.IO.Path.Combine(StateDumpPlugin.OutDir, "canvases.json"), JsonConvert.SerializeObject(new
        {
            pipeline = UnityEngine.Rendering.GraphicsSettings.currentRenderPipeline?.GetType().FullName,
            cameras, canvases, ongui = guiHosts, foreign, shaders,
            // UI drawn over the left third of the screen, lower two thirds: left HUD region.
            left = UnityEngine.Object.FindObjectsByType<UnityEngine.UI.Graphic>(UnityEngine.FindObjectsSortMode.None)
                .Where(g => g.isActiveAndEnabled && g.canvas != null)
                .Select(g => { var c = new UnityEngine.Vector3[4]; g.rectTransform.GetWorldCorners(c); return (g, c); })
                .Where(x => x.g.canvas.renderMode == UnityEngine.RenderMode.ScreenSpaceOverlay && x.c[2].x < UnityEngine.Screen.width * 0.25f && x.c[0].y < UnityEngine.Screen.height * 0.6f)
                .Select(x => $"{x.g.GetType().Name} {Path(x.g.transform)} canvas={Path(x.g.canvas.rootCanvas.transform)}").Take(60).ToList(),
            // Each overlay canvas's children three levels down, active ones only, with their screen rect.
            tree = UnityEngine.Object.FindObjectsByType<UnityEngine.Canvas>(UnityEngine.FindObjectsInactive.Exclude, UnityEngine.FindObjectsSortMode.None)
                .Where(c => c.isRootCanvas && c.renderMode == UnityEngine.RenderMode.ScreenSpaceOverlay)
                .SelectMany(c => Walk(c.transform, 0)).ToList(),
        }, Formatting.Indented));
    }

    private static IEnumerable<string> Walk(UnityEngine.Transform t, int depth)
    {
        if (!t.gameObject.activeInHierarchy)
            yield break;
        var rect = t as UnityEngine.RectTransform;
        var box = "";
        if (rect != null)
        {
            var corners = new UnityEngine.Vector3[4];
            rect.GetWorldCorners(corners);
            box = $" [{corners[0].x:F0},{corners[0].y:F0} {corners[2].x:F0},{corners[2].y:F0}]";
        }
        yield return new string(' ', depth * 2) + t.name + box;
        if (depth < 4)
            foreach (UnityEngine.Transform child in t)
                foreach (var line in Walk(child, depth + 1))
                    yield return line;
    }

    /// <summary>heroes.json: the heroes this account owns, and the one chosen for the next run.</summary>
    internal static void Heroes()
    {
        string? selected = null;
        try { selected = Data.SelectedHero.ToString(); }
        catch (Exception) { /* no run config cached yet */ }
        File.WriteAllText(System.IO.Path.Combine(StateDumpPlugin.OutDir, "heroes.json"), JsonConvert.SerializeObject(new
        {
            selected,
            random = PlayerPreferences.Data.RandomHeroEnabled,
            owned = TheBazaar.ClientCache.OwnedHeroes.HasData
                ? TheBazaar.ClientCache.OwnedHeroes.Value.Select(h => h.heroId).ToList()
                : new List<string>(),
        }, Formatting.Indented));
    }

    /// <summary>Chooses the hero for the next run the way its portrait does. HeroManager.SelectHero
    /// opens the unlock (purchase) screen for a hero the account does not own, so only an owned
    /// hero is ever passed to it.</summary>
    internal static void SelectHero(string name)
    {
        if (!Enum.TryParse<EHero>(name, true, out var hero) || hero == EHero.Common)
            throw new ArgumentException($"no hero {name}");
        if (!TheBazaar.HeroManager.OwnsHero(hero))
            throw new InvalidOperationException($"{hero} is not owned; not opening its unlock screen");
        var manager = TheBazaar.AppFramework.Services.Get<TheBazaar.HeroManager>()
                      ?? throw new InvalidOperationException("no hero manager (main menu not loaded?)");
        manager.SelectHero(hero);
    }

    private static string Path(UnityEngine.Transform t) =>
        t.parent == null ? t.name : Path(t.parent) + "/" + t.name;
}
