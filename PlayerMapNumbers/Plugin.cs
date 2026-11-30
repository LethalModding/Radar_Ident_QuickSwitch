using BepInEx;
using GameNetcodeStuff;
using System;
using System.Collections.Generic;
using System.Reflection;
using MonoMod.RuntimeDetour;
using TMPro;
using UnityEngine;

namespace Rethunk.LC.RadarIdentQuickSwitch;

[BepInPlugin(MyPluginInfo.PLUGIN_GUID, MyPluginInfo.PLUGIN_NAME, MyPluginInfo.PLUGIN_VERSION)]
public class Plugin : BaseUnityPlugin
{
    public static BepInEx.Logging.ManualLogSource LogSource { get; private set; }

    #region Configuration
    public static BepInEx.Configuration.ConfigFile config;

    public static BepInEx.Configuration.ConfigEntry<bool> configGeneralEnabled;

    private static void LoadConfig()
    {
        configGeneralEnabled = config.Bind<bool>(
            new BepInEx.Configuration.ConfigDefinition(
                "General",
                "Enabled"
            ),
            true,
            new BepInEx.Configuration.ConfigDescription(
                "Whether or not to enable the plugin. If disabled, <strong>None</strong> of the following options do anything.",
                new BepInEx.Configuration.AcceptableValueList<bool>(true, false)
            )
        );
    }
    #endregion

    #region Unity Methods
    private void Awake()
    {
        config = Config;
        LogSource = Logger;
        LoadConfig();

        LogSource.LogMessage("Applying patches to ManualCameraRenderer...");
        AddHook(typeof(ManualCameraRenderer), "Awake", [], (Action<orig_Awake, ManualCameraRenderer>)ManualCameraRenderer_Awake);
        AddHook(typeof(ManualCameraRenderer), "AddTransformAsTargetToRadar", [typeof(Transform), typeof(string), typeof(bool)], (Func<orig_AddTransformAsTargetToRadar, ManualCameraRenderer, Transform, string, bool, string>)ManualCameraRenderer_AddTransformAsTargetToRadar);
        AddHook(typeof(ManualCameraRenderer), "RemoveTargetFromRadar", [typeof(Transform)], (Action<orig_RemoveTargetFromRadar, ManualCameraRenderer, Transform>)ManualCameraRenderer_RemoveTargetFromRadar);

        LogSource.LogMessage("Applying patches to PlayerControllerB...");
        AddHook(typeof(PlayerControllerB), "KillPlayerClientRpc", [typeof(int), typeof(bool), typeof(Vector3), typeof(int), typeof(int), typeof(Vector3), typeof(bool)], (Action<orig_KillPlayerClientRpc, PlayerControllerB, int, bool, Vector3, int, int, Vector3, bool>)PlayerControllerB_KillPlayerClientRpc);
        AddHook(typeof(PlayerControllerB), "KillPlayerServerRpc", [typeof(int), typeof(bool), typeof(Vector3), typeof(int), typeof(int), typeof(Vector3), typeof(bool)], (Action<orig_KillPlayerServerRpc, PlayerControllerB, int, bool, Vector3, int, int, Vector3, bool>)PlayerControllerB_KillPlayerServerRpc);
        AddHook(typeof(PlayerControllerB), "SendNewPlayerValuesClientRpc", [typeof(ulong[])], (Action<orig_SendNewPlayerValuesClientRpc, PlayerControllerB, ulong[]>)PlayerControllerB_SendNewPlayerValuesClientRpc);
        AddHook(typeof(PlayerControllerB), "SendNewPlayerValuesServerRpc", [typeof(ulong)], (Action<orig_SendNewPlayerValuesServerRpc, PlayerControllerB, ulong>)PlayerControllerB_SendNewPlayerValuesServerRpc);
        AddHook(typeof(PlayerControllerB), "SpawnDeadBody", [typeof(int), typeof(Vector3), typeof(int), typeof(PlayerControllerB), typeof(int), typeof(Transform), typeof(Transform), typeof(Vector3)], (Action<orig_SpawnDeadBody, PlayerControllerB, int, Vector3, int, PlayerControllerB, int, Transform, Transform, Vector3>)PlayerControllerB_SpawnDeadBody);

        LogSource.LogMessage("Applying patch to Terminal...");
        AddHook(typeof(Terminal), "ParsePlayerSentence", [], (Func<orig_ParsePlayerSentence, Terminal, TerminalNode>)Terminal_ParsePlayerSentence);

        LogSource.LogInfo($"{MyPluginInfo.PLUGIN_GUID} v{MyPluginInfo.PLUGIN_VERSION} was loaded!");
    }

    private void OnDestroy()
    {
        foreach (var hook in hooks)
            hook.Dispose();
        hooks.Clear();
        LogSource.LogInfo($"{MyPluginInfo.PLUGIN_GUID} v{MyPluginInfo.PLUGIN_VERSION} was unloaded!");
    }
    #endregion

    #region Radar Identification Logic
    // tracks which GameObject belongs to which terminal quickswitch identifier
    private static readonly Dictionary<GameObject, string> playerAssignments = [];
    private static readonly Dictionary<string, GameObject> playerMapLabels = [];

    internal static void TrackAllRadarTargets()
    {
        // If we're disabled, don't do it.
        if (!configGeneralEnabled.Value) return;

        var mapScreen = StartOfRound.Instance?.mapScreen;
        if (mapScreen == null) return;

        var live = new GameObject[mapScreen.radarTargets.Count];
        for (int i = 0; i < mapScreen.radarTargets.Count; ++i)
            live[i] = mapScreen.radarTargets[i]?.transform?.gameObject;

        var newIdents = IdentTable.Assign(live);

        // Detach every moving label first, so a label moving onto a number another label still holds is not overwritten.
        var moved = new List<(string Ident, GameObject Label)>();
        foreach (var target in live)
        {
            if (target == null) continue;
            if (!playerAssignments.TryGetValue(target, out var oldIdent))
                continue;
            if (!newIdents.TryGetValue(target, out var newIdent) || oldIdent == newIdent)
                continue;
            if (!playerMapLabels.TryGetValue(oldIdent, out var existingLabel) || existingLabel == null)
                continue;
            playerMapLabels.Remove(oldIdent);
            var tmp = existingLabel.GetComponent<TextMeshPro>();
            if (tmp != null) tmp.text = newIdent;
            moved.Add((newIdent, existingLabel));
        }
        foreach (var (ident, label) in moved)
            playerMapLabels[ident] = label;

        playerAssignments.Clear();
        foreach (var kv in newIdents)
            playerAssignments[kv.Key] = kv.Value;

        foreach (var target in live)
        {
            if (target != null)
                StartTracking(target);
        }
    }

    internal static void StartTracking(GameObject target)
    {
        // If we're disabled, don't do it.
        if (!configGeneralEnabled.Value) return;

        if (target == null) return;
        GameObject mapDot = FindMapDot(target);
        if (mapDot == null) return;

        if (!playerAssignments.ContainsKey(target))
        {
            var radarTargets = StartOfRound.Instance?.mapScreen?.radarTargets;
            if (radarTargets == null) return;
            var live = new GameObject[radarTargets.Count];
            for (int i = 0; i < radarTargets.Count; ++i)
                live[i] = radarTargets[i]?.transform?.gameObject;
            foreach (var kv in IdentTable.Assign(live))
                playerAssignments[kv.Key] = kv.Value;
        }

        if (!playerAssignments.TryGetValue(target, out string identifier))
            return;

        TextMeshPro tmpText;
        if (playerMapLabels.TryGetValue(identifier, out var label) && label != null)
        {
            tmpText = label.GetComponent<TextMeshPro>();
            tmpText.text = identifier;
            return;
        }
        playerMapLabels.Remove(identifier);

        GameObject mapLabel = new();
        mapLabel.transform.SetParent(mapDot.transform, false);
        mapLabel.transform.SetLocalPositionAndRotation(new Vector3(0, 0.45f, 0), Quaternion.Euler(new Vector3(90, 0, 0)));
        mapLabel.transform.localScale = Vector3.one * 0.45f;
        mapLabel.layer = mapDot.layer;
        mapLabel.name = "MapNumber";
        mapLabel.AddComponent<Billboard>();

        tmpText = mapLabel.AddComponent<TextMeshPro>();
        tmpText.alignment = TextAlignmentOptions.Center;
        tmpText.autoSizeTextContainer = false;
        tmpText.color = Color.green;
        tmpText.maxVisibleLines = 1;
        tmpText.maxVisibleWords = 1;
        tmpText.text = identifier;

        playerMapLabels.Add(identifier, mapLabel);
    }

    internal static void StopTracking(GameObject target)
    {
        // If we're not tracking any player, we don't need to do anything.
        if (!playerAssignments.TryGetValue(target, out string ident)) return;

        // If the player has a map label, destroy it and forget about it.
        if (playerMapLabels.TryGetValue(ident, out GameObject label))
        {
            playerMapLabels.Remove(ident);
            if (label != null) Destroy(label);
        }

        // Finally, forget about the player assignment itself.
        playerAssignments.Remove(target);
    }

    private static GameObject FindMapDot(GameObject target)
    {
        GameObject dot = null;

        var player = target.GetComponent<PlayerControllerB>();
        if (player != null)
        {
            // Dead Players direct the screen to their killer OR their body
            if (player.isPlayerDead)
            {
                if (player.redirectToEnemy != null)
                {
                    dot = player.redirectToEnemy.transform.Find("Misc")?.Find("MapDot")?.gameObject;
                }
                else if (player.deadBody != null)
                {
                    dot = player.deadBody.transform.Find("MapDot")?.gameObject;
                }
            }
            else
            {
                dot = target.transform.Find("Misc")?.Find("MapDot")?.gameObject;
            }
        }

        if (dot == null)
        {
            // At this point it might be a Radar Booster
            dot = target.transform.Find("RadarBoosterDot")?.gameObject;
        }

        return dot;
    }
    #endregion

    #region Hooked (MonoMod) Methods
    private static readonly List<Hook> hooks = [];

    private static void AddHook(Type type, string name, Type[] paramTypes, Delegate handler)
    {
        const BindingFlags any = BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic;
        var target = type.GetMethod(name, any, null, paramTypes, null)
            ?? throw new MissingMethodException(type.FullName, name);
        hooks.Add(new Hook(target, handler));
    }

    private delegate void orig_Awake(ManualCameraRenderer self);
    private delegate string orig_AddTransformAsTargetToRadar(ManualCameraRenderer self, Transform newTargetTransform, string targetName, bool isNonPlayer);
    private delegate void orig_RemoveTargetFromRadar(ManualCameraRenderer self, Transform removeTransform);
    private delegate void orig_KillPlayerClientRpc(PlayerControllerB self, int playerId, bool spawnBody, Vector3 bodyVelocity, int causeOfDeath, int deathAnimation, Vector3 positionOffset, bool setOverrideDropItems);
    private delegate void orig_KillPlayerServerRpc(PlayerControllerB self, int playerId, bool spawnBody, Vector3 bodyVelocity, int causeOfDeath, int deathAnimation, Vector3 positionOffset, bool setOverrideDropItems);
    private delegate void orig_SendNewPlayerValuesClientRpc(PlayerControllerB self, ulong[] playerSteamIds);
    private delegate void orig_SendNewPlayerValuesServerRpc(PlayerControllerB self, ulong newPlayerSteamId);
    private delegate void orig_SpawnDeadBody(PlayerControllerB self, int playerId, Vector3 bodyVelocity, int causeOfDeath, PlayerControllerB deadPlayerController, int deathAnimation, Transform setPhysicsParent, Transform overridePosition, Vector3 positionOffset);
    private delegate TerminalNode orig_ParsePlayerSentence(Terminal self);

    private static void ManualCameraRenderer_Awake(
        orig_Awake orig,
        ManualCameraRenderer self
    )
    {
        orig(self);

        if (self.NetworkManager == null || !self.NetworkManager.IsListening)
            return;

        playerAssignments.Clear();
        foreach (var kv in playerMapLabels)
        {
            if (kv.Value != null)
                Destroy(kv.Value);
        }
        playerMapLabels.Clear();
        TrackAllRadarTargets();
    }

    private static string ManualCameraRenderer_AddTransformAsTargetToRadar(
        orig_AddTransformAsTargetToRadar orig,
        ManualCameraRenderer self,
        Transform newTargetTransform,
        string targetName,
        bool isNonPlayer
    )
    {
        string result = orig(self, newTargetTransform, targetName, isNonPlayer);

        StartTracking(newTargetTransform.gameObject);

        return result;
    }

    private static void ManualCameraRenderer_RemoveTargetFromRadar(
        orig_RemoveTargetFromRadar orig,
        ManualCameraRenderer self,
        Transform removeTransform
    )
    {
        orig(self, removeTransform);

        StopTracking(removeTransform.gameObject);
        TrackAllRadarTargets();
    }

    private void PlayerControllerB_KillPlayerServerRpc(
        orig_KillPlayerServerRpc orig,
        PlayerControllerB self,
        int playerId,
        bool spawnBody,
        Vector3 bodyVelocity,
        int causeOfDeath,
        int deathAnimation,
        Vector3 positionOffset,
        bool setOverrideDropItems
    )
    {
        orig(self, playerId, spawnBody, bodyVelocity, causeOfDeath, deathAnimation, positionOffset, setOverrideDropItems);

        // TODO: Downgrade to just modifying the label of the player that died
        TrackAllRadarTargets();
    }

    private void PlayerControllerB_KillPlayerClientRpc(
        orig_KillPlayerClientRpc orig,
        PlayerControllerB self,
        int playerId,
        bool spawnBody,
        Vector3 bodyVelocity,
        int causeOfDeath,
        int deathAnimation,
        Vector3 positionOffset,
        bool setOverrideDropItems
    )
    {
        orig(self, playerId, spawnBody, bodyVelocity, causeOfDeath, deathAnimation, positionOffset, setOverrideDropItems);

        // TODO: Downgrade to just modifying the label of the player that died
        TrackAllRadarTargets();
    }

    private void PlayerControllerB_SendNewPlayerValuesServerRpc(
        orig_SendNewPlayerValuesServerRpc orig,
        PlayerControllerB self,
        ulong newPlayerSteamId
    )
    {
        orig(self, newPlayerSteamId);

        // TODO: Downgrade to just modifying the label of the player that joined
        TrackAllRadarTargets();
    }

    private void PlayerControllerB_SendNewPlayerValuesClientRpc(
        orig_SendNewPlayerValuesClientRpc orig,
        PlayerControllerB self,
        ulong[] playerSteamIds
    )
    {
        orig(self, playerSteamIds);

        // TODO: Downgrade to just modifying the label of the player that joined
        TrackAllRadarTargets();
    }

    private void PlayerControllerB_SpawnDeadBody(
        orig_SpawnDeadBody orig,
        PlayerControllerB self,
        int playerId,
        Vector3 bodyVelocity,
        int causeOfDeath,
        PlayerControllerB deadPlayerController,
        int deathAnimation,
        Transform setPhysicsParent,
        Transform overridePosition,
        Vector3 positionOffset
    )
    {
        orig(self, playerId, bodyVelocity, causeOfDeath, deadPlayerController, deathAnimation, setPhysicsParent, overridePosition, positionOffset);

        // TODO: Downgrade to just modifying the label of the player that died
        TrackAllRadarTargets();
    }

    private static string RemovePunctuation(string s)
    {
        System.Text.StringBuilder stringBuilder = new();
        foreach (char c in s)
        {
            if (!char.IsPunctuation(c))
                stringBuilder.Append(c);
        }
        return stringBuilder.ToString().ToLower();
    }

    private TerminalNode Terminal_ParsePlayerSentence(
        orig_ParsePlayerSentence orig,
        Terminal self
    )
    {
        TerminalNode result = orig(self);

        // 10, 11, 12 parse errors
        if (result != self.terminalNodes.specialNodes[10]) return result;

        string str1 = RemovePunctuation(self.screenText.text.Substring(self.screenText.text.Length - self.textAdded));
        if (!IdentTable.TryQuickSwitchIndex(
            configGeneralEnabled.Value,
            str1,
            StartOfRound.Instance.mapScreen.radarTargets.Count,
            out int playerIndex))
        {
            return result;
        }

        var controller = StartOfRound.Instance.mapScreen.radarTargets[playerIndex].transform.gameObject.GetComponent<PlayerControllerB>();
        if (controller != null && !controller.isPlayerControlled && !controller.isPlayerDead && controller.redirectToEnemy == null)
        {
            return null;
        }
        StartOfRound.Instance.mapScreen.SwitchRadarTargetAndSync(playerIndex);

        return self.terminalNodes.specialNodes[20];
    }
    #endregion
}

public class Billboard : MonoBehaviour
{
    public void Update()
    {
        // Forces the object to rotate "North" respective to the Manual Camera Renderer
        gameObject.transform.rotation = Quaternion.Euler(90, -45, 0);
    }
}