using System;
using System.Collections.Generic;
using Vector2 = System.Numerics.Vector2;
using Vector4 = System.Numerics.Vector4;
using Dalamud.Bindings.ImGui;
using Dalamud.Game.ClientState.Conditions;
using Dalamud.Game.ClientState.Objects.Types;
using Dalamud.Game.Gui.Dtr;
using Dalamud.Game.Text.SeStringHandling;
using Dalamud.Interface.ManagedFontAtlas;
using FFXIVClientStructs.FFXIV.Client.Game.Character;
using FFXIVClientStructs.FFXIV.Client.Game.Object;
using FFXIVClientStructs.FFXIV.Client.Graphics;
using FFXIVClientStructs.FFXIV.Client.UI;
using FFXIVClientStructs.FFXIV.Component.GUI;
using Bounds = FFXIVClientStructs.FFXIV.Common.Math.Bounds;

namespace CharacterHeight;

public sealed unsafe class HeightOverlay : IDisposable {
    private const double HoldSeconds = 0.22;
    private const float JutSeconds = 0.15f;
    private const float RestSeconds = 1.05f;
    private const string OwnHeightTitle = "Character height";
    private const float OwnFlashPop = 0.2f;
    private const float OwnFlashLift = 4f;
    // The server bar's text draws 19 px tall at standard UI.
    private const float OwnBarDrawnHeight = 19f;
    private static readonly string[] TargetAddonNames = ["_TargetInfoMainTarget", "_TargetInfo"];

    private readonly Configuration config;
    private readonly IFontHandle axisFont;
    private readonly Dictionary<string, HeightMemory> heights = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<int, string> castRowNames = new();
    private readonly Action openConfig;
    private IDtrBarEntry? ownHeightEntry;
    private string ownLabel = string.Empty;
    private ActiveFlash ownFlash;
    private float ownBarPx;
    private Vector2 ownDrawnSize;
#if DEBUG
    public string ServerBarDebug { get; private set; } = "Server bar: hidden";
#endif

    public HeightOverlay(Configuration config, IFontHandle axisFont, Action openConfig) {
        this.config = config;
        this.axisFont = axisFont;
        this.openConfig = openConfig;
    }

    public void Dispose() {
        if (ownHeightEntry == null) return;
        ownHeightEntry.Remove();
        ownHeightEntry = null;
    }

    public void Draw() {
        var player = Service.Objects.LocalPlayer;
        if (player == null) {
            HideOwnHeightBar();
            return;
        }

        HeightCalculator.TryMeasure((GameObject*)player.Address, config, out _);
        UpdateOwnHeightBar();

        if (!axisFont.Available
            || Service.GameGui.GameUiHidden
            || (config.HideInCombat && Service.Condition[ConditionFlag.InCombat])
            || (config.HideInCutscene && Service.Condition.Any(ConditionFlag.WatchingCutscene, ConditionFlag.WatchingCutscene78))) {
            RestoreOwnHeightText();
            return;
        }

        using var locked = axisFont.TryLock(out _);
        if (locked == null) {
            RestoreOwnHeightText();
            return;
        }

        var font = locked.ImFont;
        if (font.IsNull) {
            RestoreOwnHeightText();
            return;
        }

        if (config.ShowParty)
            DrawParty(font);

        if (config.ShowTarget)
            DrawTarget(font);

        DrawOwnHeightFlash(font);
        PruneHeights(ImGui.GetTime());
    }

    private void DrawParty(ImFontPtr font) {
        var addon = Service.GameGui.GetAddonByName<AddonPartyList>("_PartyList");
        if (addon == null || !addon->IsVisible || !addon->IsReady) return;

        Bounds rootBounds;
        addon->GetRootBounds(&rootBounds);
        if (rootBounds.Width <= 0 || rootBounds.Height <= 0) return;

        var drawLeft = config.Side == PartyLabelSide.Left;

        var members = addon->PartyMembers;
        var memberCount = Math.Clamp(addon->MemberCount, 0, members.Length);
        var partyNames = ResolvePartyNames(addon, memberCount);
        for (var i = 0; i < memberCount; i++) {
            var partyName = partyNames[i];
            if (string.IsNullOrWhiteSpace(partyName)) continue;
            var member = members[i];
            DrawPartyRow(
                font,
                member.Name,
                member.NameAndBarsContainer,
                (AtkResNode*)member.CastingProgressBar,
                member.CastingActionName,
                rootBounds,
                drawLeft,
                partyName,
                partyRow: true);
        }

        var trusts = addon->TrustMembers;
        var trustCount = Math.Clamp(addon->TrustCount, 0, trusts.Length);
        for (var i = 0; i < trustCount; i++) {
            var trust = trusts[i];
            var trustName = TrustRowName(trust.Name, trust.CastingActionName, i + 32);
            if (string.IsNullOrWhiteSpace(trustName)) continue;
            DrawPartyRow(
                font,
                trust.Name,
                trust.NameAndBarsContainer,
                (AtkResNode*)trust.CastingProgressBar,
                trust.CastingActionName,
                rootBounds,
                drawLeft,
                trustName,
                partyRow: false);
        }

        PruneCastRowNames(memberCount, trustCount);
    }

    private void DrawPartyRow(
        ImFontPtr font,
        AtkTextNode* nameNode,
        AtkResNode* rowNode,
        AtkResNode* castBar,
        AtkTextNode* castName,
        Bounds rootBounds,
        bool drawLeft,
        string rowName,
        bool partyRow) {
        if (!IsRowVisible(nameNode, rowNode, castBar, castName)) return;
        if (nameNode == null || string.IsNullOrWhiteSpace(rowName)) return;

        var label = LabelForRow(rowName, partyRow, out var loaded, out var actorName, out var centimeters);
        if (label == null) return;
        if (loaded && config.ShowOwnOnWorldBar && IsLocalPlayer(actorName)) return;

        var fill = ToColor(nameNode->TextColor);
        var edge = ToEdge(nameNode->EdgeColor);
        if (!loaded) {
            fill = Dim(fill);
            edge = Dim(edge);
        }

        var flash = loaded ? NoteHeight(actorName, centimeters) : default;
        var anchor = RowAnchor((AtkResNode*)nameNode, (AtkResNode*)castName, castBar);
        DrawBeside(
            font,
            label,
            nameNode,
            rootBounds.Pos1.X,
            rootBounds.Pos2.X,
            drawLeft,
            fill,
            edge,
            besideNode: false,
            flash: flash,
            anchorNode: anchor == (AtkResNode*)nameNode ? null : anchor);
    }

    private void DrawTarget(ImFontPtr font) {
        var target = Service.Targets.Target;
        if (target == null) return;

        var targetName = target.Name.ToString() ?? string.Empty;
        if (string.IsNullOrWhiteSpace(PlainName(targetName))) return;

        if (!TryLabel(target, out var label, out var centimeters)) return;
        var flash = NoteHeight(PlainName(targetName), centimeters);

        foreach (var addonName in TargetAddonNames) {
            var addon = Service.GameGui.GetAddonByName<AtkUnitBase>(addonName);
            if (addon == null || !addon->IsVisible || !addon->IsReady || addon->RootNode == null) continue;

            var nameNode = FindText(addon->RootNode, targetName);
            if (nameNode == null) continue;

            Bounds nameBounds;
            ((AtkResNode*)nameNode)->GetBounds(&nameBounds);
            var bar = FindHpBar(addon->RootNode, nameBounds);
            if (bar == null) return;

            DrawAboveBar(font, label, nameNode, bar, ToColor(nameNode->TextColor), ToEdge(nameNode->EdgeColor), flash, addonName);
            return;
        }
    }

    private string? LabelForRow(string rowName, bool partyRow, out bool loaded, out string actorName, out float centimeters) {
        loaded = false;
        actorName = string.Empty;
        centimeters = 0f;
        if (!TryResolve(rowName, partyRow, out var actor, out var unloadedPartyMember))
            return null;
        if (unloadedPartyMember || actor == null)
            return "—";

        if (!TryLabel(actor, out var label, out centimeters)) return null;
        loaded = true;
        actorName = PlainName(actor.Name.ToString());
        return label;
    }

    private bool TryLabel(IGameObject actor, out string label, out float centimeters) {
        label = string.Empty;
        centimeters = 0f;
        if (actor.Address == nint.Zero) return false;
        if (!HeightCalculator.TryMeasure((GameObject*)actor.Address, config, out var sample)) return false;
        centimeters = sample.ShownCentimeters;
        label = HeightCalculator.Format(centimeters, config.Unit, config.Decimals, config.CondenseHugeSizes);
        if (config.IncludeHeelOffset
            && HeightCalculator.TryHeelOffset((GameObject*)actor.Address, out var heel)) {
            centimeters += heel;
            label = HeightCalculator.Format(centimeters, config.Unit, config.Decimals, config.CondenseHugeSizes)
                + " (" + HeightCalculator.FormatOffset(heel, centimeters, config.Unit, config.Decimals, config.CondenseHugeSizes) + ")";
        }

        return true;
    }

    private ActiveFlash NoteHeight(string name, float centimeters) {
        if (string.IsNullOrWhiteSpace(name) || !float.IsFinite(centimeters)) return default;

        var now = ImGui.GetTime();
        if (!heights.TryGetValue(name, out var memory)) {
            heights[name] = new HeightMemory { Centimeters = centimeters, SeenAt = now, SampledAt = now, ChangedAt = now };
            return default;
        }

        var step = memory.SampledAt > 0d ? (float)Math.Min(Math.Max(0d, now - memory.SampledAt), 0.1d) : 0f;
        memory.SampledAt = now;
        memory.SeenAt = now;
        var previous = HeightCalculator.Format(memory.Centimeters, config.Unit, config.Decimals, config.CondenseHugeSizes);
        var next = HeightCalculator.Format(centimeters, config.Unit, config.Decimals, config.CondenseHugeSizes);
        if (!string.Equals(previous, next, StringComparison.Ordinal)) {
            var delta = centimeters - memory.Centimeters;
            if (delta != 0f) {
                memory.Direction = delta > 0f ? 1 : -1;
                memory.ChangedAt = now;
            }
        }

        memory.Centimeters = centimeters;
        if (!config.FlashChanges || memory.Direction == 0) {
            memory.Energy = 0f;
            return default;
        }

        if (now - memory.ChangedAt <= HoldSeconds)
            memory.Energy = MathF.Min(1f, memory.Energy + step / JutSeconds);
        else
            memory.Energy = MathF.Max(0f, memory.Energy - step / RestSeconds);

        if (memory.Energy <= 0.001f) return default;
        return new ActiveFlash(memory.Direction, memory.Energy);
    }

    private void UpdateOwnHeightBar() {
        if (!config.ShowOwnOnWorldBar) {
            HideOwnHeightBar();
            return;
        }

        var player = Service.Objects.LocalPlayer;
        if (player == null || !TryLabel(player, out var label, out var centimeters)) {
            HideOwnHeightBar();
            return;
        }

        var entry = EnsureOwnHeightEntry(label);
        ownLabel = label;
        ownFlash = NoteHeight(PlainName(player.Name.ToString()), centimeters);
        entry.Text = ownFlash.Active ? new string(' ', Math.Max(label.Length, 1)) : label;
        entry.Shown = true;
    }

    private void DrawOwnHeightFlash(ImFontPtr font) {
        if (ownHeightEntry == null || !ownHeightEntry.Shown || string.IsNullOrEmpty(ownLabel)) {
            NoteServerBar("Server bar: hidden");
            return;
        }

        var bounds = ownHeightEntry.ScreenBounds;
        var gameBox = bounds.Max - bounds.Min;
        var screenScale = OverlayScale(out var origin);
        // ScreenBounds adds the node's local width, which skips the high-resolution UI scale.
        var barScale = DtrBarScale();
        Bounds nodeBounds = default;
        var matchError = float.PositiveInfinity;
        var textNode = gameBox.X >= 2f && gameBox.Y >= 2f
            ? FindDtrTextNode(bounds.Min, bounds.Max, out nodeBounds, out matchError)
            : null;
        if (textNode != null && textNode->Width > 0 && nodeBounds.Width > 0)
            barScale = nodeBounds.Width / textNode->Width;
        if (!float.IsFinite(barScale) || barScale <= 0.01f) barScale = 1f;
        var slotMin = textNode != null ? new Vector2(nodeBounds.Pos1.X, nodeBounds.Pos1.Y) : bounds.Min;
        var slotMax = textNode != null
            ? new Vector2(nodeBounds.Pos2.X, nodeBounds.Pos2.Y)
            : bounds.Min + gameBox * barScale;
        var slotBox = slotMax - slotMin;
        // The server bar text ignores the label text size setting, so the stand-in follows the bar's own font.
        var guessPx = textNode != null
            ? FontPixels((AtkResNode*)textNode, nodeBounds)
            : slotBox.Y >= 8f ? Math.Clamp(slotBox.Y * 0.92f, 12f, 48f) : 16f;
        // The game font draws wider than ours at the same size, so match the width the bar actually drew.
        if (textNode != null && !ownFlash.Active) {
            var guessWidth = Measure(font, guessPx, ownLabel).X;
            var matched = guessWidth > 1f ? guessPx * DrawnNameWidth((AtkResNode*)textNode, nodeBounds) / guessWidth : 0f;
            if (float.IsFinite(matched) && matched is >= 8f and <= 64f)
                ownBarPx = matched;
            // The bar text is blank spaces during a flash, so keep the last size it drew with the label.
            if (TryDrawnTextSize(textNode, nodeBounds, out var drawn))
                ownDrawnSize = drawn;
        }

        var idlePx = ownBarPx > 0f ? ownBarPx : guessPx;
        var gameIdle = Measure(font, idlePx, ownLabel);
        var reserve = config.FlashChanges ? idlePx * 0.6f + gameIdle.X * OwnFlashPop * 0.5f : 0f;
        var requested = (gameIdle.X + reserve) / barScale;
        ownHeightEntry.MinimumWidth = (ushort)Math.Clamp((int)MathF.Ceiling(requested), 1, 400);
        var drawnWidth = textNode != null ? DrawnNameWidth((AtkResNode*)textNode, nodeBounds) : gameIdle.X;
        var alignment = textNode != null ? textNode->AlignmentType.ToString() : "right";
        var errorText = float.IsFinite(matchError) ? $"{matchError:0.0}" : "none";
        var measured = textNode != null && ownDrawnSize.Y >= 4f;
        var center = slotMin.Y + slotBox.Y * 0.5f;
        // The drawn box carries line spacing above the letters, so center on the slot and grow the raise with the drawn height.
        var textScale = measured ? ownDrawnSize.Y / OwnBarDrawnHeight : barScale;
        var lift = OwnFlashLift * textScale;
        var restingTop = center - gameIdle.Y * 0.5f - lift;
        var drawnText = measured ? $"{ownDrawnSize.X:0}x{ownDrawnSize.Y:0}" : "none";
        NoteServerBar(
            $"Server bar: box {slotMin.X:0}..{slotMax.X:0}  node {(textNode != null ? "found" : "none")} ({errorText}, {alignment})  drawn width {drawnWidth:0}  drawn {drawnText}  text {gameIdle.Y:0.0}  center {center:0.0}  lift {lift:0.0}  bar scale {barScale:0.00}  screen scale {screenScale.X:0.000}, {screenScale.Y:0.000}");
        if (!ownFlash.Active || gameBox.X < 2f || gameBox.Y < 2f) return;

        var min = origin + slotMin * screenScale;
        var max = origin + slotMax * screenScale;
        var drawPx = idlePx * screenScale.Y;
        var idleSize = Measure(font, drawPx, ownLabel);
        // Let the plain text show through as the glow fades out.
        var handoff = ownFlash.Fade < 0.4f;
        ownHeightEntry.Text = handoff ? ownLabel : new string(' ', Math.Max(ownLabel.Length, 1));
        var presence = handoff ? ownFlash.Fade / 0.4f : 1f;
        var pop = 1f + OwnFlashPop * ownFlash.Fade;
        var textSize = Measure(font, drawPx * pop, ownLabel);
        var restingPos = new Vector2(
            AlignedTextX(textNode, min.X, max.X, idleSize.X),
            origin.Y + restingTop * screenScale.Y);
        var pos = restingPos + idleSize * 0.5f - textSize * 0.5f;
        var color = FlashColor(ownFlash.Direction);
        var thickness = MathF.Max(1f, MathF.Round(drawPx * pop / 16f));
        var arrowHeight = MathF.Max(6f, drawPx * pop * 0.42f);
        var arrowReach = arrowHeight * 0.85f + MathF.Max(2f, drawPx * pop * 0.14f);
        if (GameWindowCovers(
            new Vector2(pos.X - thickness, pos.Y - thickness),
            new Vector2(pos.X + textSize.X + thickness + arrowReach, pos.Y + textSize.Y + thickness),
            "_DTR"))
            return;
        var fill = WithAlpha(LerpColor(ImGui.ColorConvertFloat4ToU32(new Vector4(1f, 1f, 1f, 1f)), color, ownFlash.Fade), presence);
        var edge = WithAlpha(ImGui.ColorConvertFloat4ToU32(new Vector4(0f, 0f, 0f, 1f)), presence);
        DrawGlow(font, drawPx * pop, pos, textSize, ownLabel, color, ownFlash.Fade * presence);
        DrawOutlined(font, drawPx * pop, pos, MathF.Max(1f, MathF.Round(drawPx * pop / 16f)), fill, edge, ownLabel);
        DrawChangeArrow(pos, textSize, drawPx * pop, false, ownFlash.Direction, color, ownFlash.Fade * presence);
    }

    // Game screen pixels to the overlay. Scale is 1 on a normal window, and grows where the render size and the overlay differ.
    private static Vector2 OverlayScale(out Vector2 origin) {
        var viewport = ImGui.GetMainViewport();
        origin = viewport.Pos;
        var device = FFXIVClientStructs.FFXIV.Client.Graphics.Kernel.Device.Instance();
        if (device == null || device->Width <= 0 || device->Height <= 0) return Vector2.One;

        var scale = viewport.Size / new Vector2(device->Width, device->Height);
        if (!float.IsFinite(scale.X) || scale.X <= 0.01f) scale.X = 1f;
        if (!float.IsFinite(scale.Y) || scale.Y <= 0.01f) scale.Y = 1f;
        return scale;
    }

    // The high-resolution UI setting scales _DTR. ScreenBounds does not include it.
    private static float DtrBarScale() {
        var addon = Service.GameGui.GetAddonByName<AtkUnitBase>("_DTR");
        if (addon == null) return 1f;
        var scale = addon->Scale;
        if (!float.IsFinite(scale) || scale <= 0.01f) return 1f;
        return scale;
    }

    private void NoteServerBar(string line) {
#if DEBUG
        ServerBarDebug = line;
#endif
    }

    private static AtkTextNode* FindDtrTextNode(Vector2 min, Vector2 max, out Bounds nodeBounds, out float error) {
        nodeBounds = default;
        error = float.PositiveInfinity;
        var addon = Service.GameGui.GetAddonByName<AtkUnitBase>("_DTR");
        if (addon == null || !addon->IsVisible || addon->RootNode == null) return null;

        AtkTextNode* found = null;
        var tolerance = MathF.Max(2.5f, MathF.Abs(max.Y - min.Y) * 0.15f);
        var bestError = tolerance;
        VisitDtrText(addon->RootNode, min, ref found, ref nodeBounds, ref bestError, ref error);
        return found;
    }

    private static void VisitDtrText(AtkResNode* node, Vector2 min, ref AtkTextNode* found, ref Bounds foundBounds, ref float bestError, ref float closest) {
        if (node == null || !node->IsVisible()) return;

        if (node->GetNodeType() == NodeType.Text) {
            Bounds bounds;
            node->GetBounds(&bounds);
            var error = MathF.Max(MathF.Abs(bounds.Pos1.X - min.X), MathF.Abs(bounds.Pos1.Y - min.Y));
            if (error < closest) closest = error;
            if (error < bestError) {
                found = node->GetAsAtkTextNode();
                foundBounds = bounds;
                bestError = error;
            }
        }

        if (node->GetNodeType() == NodeType.Component) {
            var component = node->GetComponent();
            if (component != null && component->UldManager.NodeList != null) {
                var list = component->UldManager.NodeList;
                var count = component->UldManager.NodeListCount;
                for (var i = 0; i < count; i++)
                    VisitDtrText(list[i], min, ref found, ref foundBounds, ref bestError, ref closest);
            }
        }

        for (var child = node->ChildNode; child != null; child = child->PrevSiblingNode)
            VisitDtrText(child, min, ref found, ref foundBounds, ref bestError, ref closest);
    }

    private static float AlignedTextX(AtkTextNode* textNode, float left, float right, float width) {
        // The server bar draws its label from the right. A missed node used to pin the flash to the left edge.
        if (textNode == null) return right - width;
        return textNode->AlignmentType switch {
            AlignmentType.Top or AlignmentType.Center or AlignmentType.Bottom => left + (right - left - width) * 0.5f,
            AlignmentType.TopRight or AlignmentType.Right or AlignmentType.BottomRight => right - width,
            _ => left,
        };
    }

    private IDtrBarEntry EnsureOwnHeightEntry(string text) {
        if (ownHeightEntry != null) return ownHeightEntry;

        try {
            ownHeightEntry = Service.DtrBar.Get(OwnHeightTitle, text);
        } catch (ArgumentException) {
            Service.DtrBar.Remove(OwnHeightTitle);
            ownHeightEntry = Service.DtrBar.Get(OwnHeightTitle, text);
        }

        ownHeightEntry.Tooltip = "Your character height. Click to open settings.";
        ownHeightEntry.OnClick = _ => openConfig();
        return ownHeightEntry;
    }

    private void RestoreOwnHeightText() {
        if (ownHeightEntry == null || string.IsNullOrEmpty(ownLabel)) return;
        ownHeightEntry.Text = ownLabel;
    }

    private void HideOwnHeightBar() {
        ownLabel = string.Empty;
        ownFlash = default;
        NoteServerBar("Server bar: hidden");
        if (ownHeightEntry == null) return;
        ownHeightEntry.Shown = false;
    }

    private static bool IsLocalPlayer(string actorName) {
        var player = Service.Objects.LocalPlayer;
        if (player == null || string.IsNullOrWhiteSpace(actorName)) return false;
        return string.Equals(PlainName(player.Name.ToString()), actorName, StringComparison.OrdinalIgnoreCase);
    }

    private void PruneHeights(double now) {
        List<string>? stale = null;
        foreach (var pair in heights) {
            if (now - pair.Value.SeenAt <= 5d) continue;
            stale ??= [];
            stale.Add(pair.Key);
        }

        if (stale == null) return;
        foreach (var name in stale)
            heights.Remove(name);
    }

    private static bool TryResolve(string rowName, bool partyRow, out IGameObject? actor, out bool unloadedPartyMember) {
        actor = null;
        unloadedPartyMember = false;

        Dalamud.Game.ClientState.Party.IPartyMember? best = null;
        var bestScore = 0;
        foreach (var member in Service.PartyList) {
            if (member == null) continue;
            var score = MatchScore(rowName, member.Name.ToString());
            if (score <= bestScore) continue;
            best = member;
            bestScore = score;
        }

        if (best != null)
            return ResolvePartyMember(best, out actor, out unloadedPartyMember);

        var player = Service.Objects.LocalPlayer;
        if (player != null && MatchScore(rowName, player.Name.ToString()) > 0) {
            actor = player;
            return true;
        }

        if (partyRow) return false;
        actor = FindSpawned(rowName);
        return actor != null;
    }

    private static bool ResolvePartyMember(Dalamud.Game.ClientState.Party.IPartyMember member, out IGameObject? actor, out bool unloadedPartyMember) {
        actor = member.GameObject ?? FindSpawned(member.Name.ToString() ?? string.Empty);
        unloadedPartyMember = actor == null;
        return true;
    }

    private static IGameObject? FindSpawned(string name) {
        IGameObject? best = null;
        var bestScore = 0;
        foreach (var candidate in Service.Objects) {
            if (candidate == null) continue;
            var score = MatchScore(name, candidate.Name.ToString());
            if (score <= bestScore) continue;
            best = candidate;
            bestScore = score;
        }

        return best;
    }

    private static int MatchScore(string? rowText, string? actorName) {
        var row = NormalizeName(rowText);
        var actor = NormalizeName(actorName);
        if (row.Length == 0 || actor.Length == 0) return 0;
        if (row.Equals(actor, StringComparison.OrdinalIgnoreCase)) return 1000;

        // The party list clips long names ("Mireya Dragons…").
        if (row.Length >= 4 && actor.StartsWith(row, StringComparison.OrdinalIgnoreCase))
            return 800 - (actor.Length - row.Length);
        if (actor.Length >= 4 && row.StartsWith(actor, StringComparison.OrdinalIgnoreCase))
            return 700 - (row.Length - actor.Length);
        if (actor.Length >= 4 && ContainsAtBoundary(row, actor))
            return 600 - (row.Length - actor.Length);
        return 0;
    }

    private static bool ContainsAtBoundary(string text, string part) {
        var index = 0;
        while (index < text.Length) {
            index = text.IndexOf(part, index, StringComparison.OrdinalIgnoreCase);
            if (index < 0) return false;
            var before = index == 0 || !char.IsLetterOrDigit(text[index - 1]);
            var afterIndex = index + part.Length;
            var after = afterIndex >= text.Length || !char.IsLetterOrDigit(text[afterIndex]);
            if (before && after) return true;
            index++;
        }

        return false;
    }

    private static string NormalizeName(string? text) {
        text = StripPayloads(text);
        text = PlainName(text);
        if (text.Length == 0) return string.Empty;

        while (text.Length > 0) {
            if (text.EndsWith("...", StringComparison.Ordinal)) {
                text = text[..^3].TrimEnd();
                continue;
            }

            var last = text[^1];
            if (last is '.' or '\u2026' or '\u2025' or '\u22EF') {
                text = text[..^1].TrimEnd();
                continue;
            }

            break;
        }

        var separator = text.IndexOfAny(['\u30FB', '\u00B7', '\uFF65']);
        if (separator > 0)
            text = text[..separator];

        return StripLeadingLevel(text.Trim());
    }

    private static string StripPayloads(string? text) {
        if (string.IsNullOrEmpty(text)) return string.Empty;
        var chars = new char[text.Length];
        var count = 0;
        for (var i = 0; i < text.Length; i++) {
            var character = text[i];
            if (character == '\u0002') {
                var end = text.IndexOf('\u0003', i + 1);
                if (end < 0) break;
                i = end;
                continue;
            }

            if (character < ' ' || character is '\u200B' or '\u200C' or '\u200D' or '\uFEFF' or '\u2060')
                continue;

            chars[count++] = character;
        }

        return new string(chars, 0, count);
    }

    private static string StripLeadingLevel(string name) {
        var index = 0;
        if (name.Length >= 2
            && (name[0] == 'L' || name[0] == 'l')
            && (name[1] == 'V' || name[1] == 'v')) {
            index = 2;
            if (index < name.Length && name[index] == '.') index++;
        }

        var digits = index;
        while (digits < name.Length && digits - index < 3 && char.IsDigit(name[digits]))
            digits++;

        if (digits == index || digits >= name.Length || !char.IsWhiteSpace(name[digits]))
            return name.Trim();

        return name[(digits + 1)..].Trim();
    }

    private void DrawBeside(
        ImFontPtr font,
        string text,
        AtkTextNode* style,
        int frameLeft,
        int frameRight,
        bool drawLeft,
        uint fill,
        uint edge,
        bool besideNode,
        float extendRight = 0f,
        ActiveFlash flash = default,
        bool raise = false,
        AtkResNode* anchorNode = null) {
        var anchor = anchorNode != null ? anchorNode : (AtkResNode*)style;
        if (anchor == null || style == null || string.IsNullOrEmpty(text)) return;

        Bounds anchorBounds;
        anchor->GetBounds(&anchorBounds);
        var restingPx = FontPixels((AtkResNode*)style, anchorBounds) * TextScale;
        var restingSize = Measure(font, restingPx, text);
        var pad = 6f * MathF.Max(1f, restingPx / 16f);
        var y = anchorBounds.Pos1.Y + (anchorBounds.Height - restingSize.Y) * 0.5f;
        if (!besideNode || raise)
            y -= MathF.Max(3f, restingPx * 0.28f);

        float x;
        if (besideNode) {
            x = anchorBounds.Pos1.X + DrawnNameWidth(anchor, anchorBounds) + MathF.Max(0f, extendRight) + pad;
        } else if (drawLeft) {
            x = frameLeft - restingSize.X - pad;
        } else {
            x = frameRight + pad;
        }

        if (!besideNode) {
            x += config.PartyOffsetX;
            y += config.PartyOffsetY;
        }

        DrawScaled(font, text, new Vector2(x, y), restingPx, restingSize, fill, edge, flash, !besideNode && drawLeft, hostAddon: "_PartyList");
    }

    private void DrawAboveBar(ImFontPtr font, string text, AtkTextNode* nameNode, AtkResNode* bar, uint fill, uint edge, ActiveFlash flash, string hostAddon) {
        Bounds nameBounds;
        ((AtkResNode*)nameNode)->GetBounds(&nameBounds);
        Bounds barBounds;
        bar->GetBounds(&barBounds);
        var restingPx = FontPixels((AtkResNode*)nameNode, nameBounds) * TextScale;
        var restingSize = Measure(font, restingPx, text);
        var gap = MathF.Max(2f, restingPx * 0.2f);
        var anchor = new Vector2(barBounds.Pos2.X, barBounds.Pos1.Y - gap);
        DrawScaled(font, text, anchor, restingPx, restingSize, fill, edge, flash, false, pinBottomRight: true, hostAddon: hostAddon);
    }

    private float TextScale => Math.Clamp(config.TextScale <= 0f ? 1f : config.TextScale, 0.75f, 2f);

    private static void DrawScaled(ImFontPtr font, string text, Vector2 restingPos, float restingPx, Vector2 restingSize, uint fill, uint edge, ActiveFlash flash, bool arrowOnLeft, bool pinBottomRight = false, string? hostAddon = null) {
        var pop = flash.Active ? 1f + 0.12f * flash.Fade : 1f;
        var fontPx = restingPx * pop;
        var textSize = pop <= 1.001f ? restingSize : Measure(font, fontPx, text);
        var thickness = MathF.Max(1f, MathF.Round(fontPx / 16f));
        var pos = pinBottomRight
            ? new Vector2(restingPos.X - textSize.X - thickness, restingPos.Y - textSize.Y - thickness)
            : restingPos + restingSize * 0.5f - textSize * 0.5f;
        var arrowReach = 0f;
        if (flash.Active) {
            var arrowHeight = MathF.Max(6f, fontPx * 0.42f);
            arrowReach = arrowHeight * 0.85f + MathF.Max(2f, fontPx * 0.14f);
        }

        var min = new Vector2(pos.X - thickness - (arrowOnLeft ? arrowReach : 0f), pos.Y - thickness);
        var max = new Vector2(pos.X + textSize.X + thickness + (arrowOnLeft ? 0f : arrowReach), pos.Y + textSize.Y + thickness);
        if (GameWindowCovers(min, max, hostAddon)) return;
        if (!flash.Active) {
            DrawOutlined(font, fontPx, pos, thickness, fill, edge, text);
            return;
        }

        var flashColor = FlashColor(flash.Direction);
        DrawGlow(font, fontPx, pos, textSize, text, flashColor, flash.Fade);
        fill = LerpColor(fill, flashColor, flash.Fade);
        DrawOutlined(font, fontPx, pos, thickness, fill, edge, text);
        DrawChangeArrow(pos, textSize, fontPx, arrowOnLeft, flash.Direction, flashColor, flash.Fade);
    }

    private static AtkResNode* FindHpBar(AtkResNode* root, Bounds nameBounds) {
        AtkResNode* best = null;
        var bestScore = float.NegativeInfinity;
        VisitBar(root, nameBounds, ref best, ref bestScore);
        return best;
    }

    private static void VisitBar(AtkResNode* node, Bounds nameBounds, ref AtkResNode* best, ref float bestScore) {
        if (node == null || !node->IsVisible()) return;

        var type = node->GetNodeType();
        if (type != NodeType.Text) {
            Bounds bounds;
            node->GetBounds(&bounds);
            var width = (float)bounds.Width;
            var height = (float)bounds.Height;
            var belowName = bounds.Pos1.Y >= nameBounds.Pos1.Y - 4f;
            var close = bounds.Pos1.Y <= nameBounds.Pos2.Y + MathF.Max(nameBounds.Height, 8f) * 2.5f;
            var overlap = MathF.Min(bounds.Pos2.X, nameBounds.Pos2.X + 480f) - MathF.Max(bounds.Pos1.X, nameBounds.Pos1.X - 120f);
            if (belowName && close && overlap >= 40f && width >= 100f && height is >= 6f and <= 36f && width >= height * 6f) {
                var gap = MathF.Abs(bounds.Pos1.Y - nameBounds.Pos2.Y);
                var score = width - gap * 4f;
                if (score > bestScore) {
                    best = node;
                    bestScore = score;
                }
            }
        }

        if (type == NodeType.Component) {
            var component = node->GetComponent();
            if (component != null && component->UldManager.NodeList != null) {
                var list = component->UldManager.NodeList;
                var count = component->UldManager.NodeListCount;
                for (var i = 0; i < count; i++)
                    VisitBar(list[i], nameBounds, ref best, ref bestScore);
            }
        }

        for (var child = node->ChildNode; child != null; child = child->PrevSiblingNode)
            VisitBar(child, nameBounds, ref best, ref bestScore);
    }

    private static float DrawnNameWidth(AtkResNode* anchor, Bounds screenBounds) {
        var text = anchor->GetAsAtkTextNode();
        if (text == null) return screenBounds.Width;

        ushort width = 0;
        ushort height = 0;
        text->GetTextDrawSize(&width, &height, considerScale: false);
        var localHeight = anchor->Height;
        var scale = localHeight > 0 && screenBounds.Height > 0 ? screenBounds.Height / (float)localHeight : 1f;
        if (!float.IsFinite(scale) || scale <= 0.1f) scale = 1f;
        return width * scale;
    }

    // The glyph box the game drew, in screen pixels. Its own scale flag skips the high-resolution UI scale on the parent.
    private static bool TryDrawnTextSize(AtkTextNode* text, Bounds screenBounds, out Vector2 size) {
        size = default;
        if (text == null) return false;

        ushort width = 0;
        ushort height = 0;
        text->GetTextDrawSize(&width, &height, considerScale: false);
        var localHeight = text->AtkResNode.Height;
        var scale = localHeight > 0 && screenBounds.Height > 0 ? screenBounds.Height / (float)localHeight : 1f;
        if (!float.IsFinite(scale) || scale <= 0.1f) scale = 1f;
        size = new Vector2(width, height) * scale;
        return size.Y is >= 4f and <= 200f;
    }

    private static Vector2 Measure(ImFontPtr font, float fontPx, string text) {
        var baked = font.FontSize;
        var scale = baked > 0.01f ? fontPx / baked : 1f;
        var width = 0f;
        foreach (var character in text)
            width += font.GetCharAdvance(character);

        var height = (font.Ascent - font.Descent) * scale;
        if (height <= 0f) height = fontPx;
        return new Vector2(width * scale, height);
    }

    private static float FontPixels(AtkResNode* node, Bounds screenBounds) {
        var text = node->GetAsAtkTextNode();
        var fontSize = text != null && text->FontSize > 0 ? text->FontSize : 14f;
        var localHeight = node->Height;
        var scale = localHeight > 0 && screenBounds.Height > 0 ? screenBounds.Height / (float)localHeight : 1f;
        if (!float.IsFinite(scale) || scale <= 0.1f) scale = 1f;
        return Math.Clamp(fontSize * scale, 10f, 48f);
    }

    private static bool GameWindowCovers(Vector2 min, Vector2 max, string? hostAddon) {
        var stage = AtkStage.Instance();
        if (stage == null) return false;
        var manager = stage->RaptureAtkUnitManager;
        if (manager == null) return false;

        if (ListCovers(&manager->DepthLayerOneList, min, max, hostAddon, requireWindow: true)) return true;
        if (ListCovers(&manager->DepthLayerTwoList, min, max, hostAddon, requireWindow: true)) return true;
        if (ListCovers(&manager->DepthLayerThreeList, min, max, hostAddon, requireWindow: true)) return true;
        if (ListCovers(&manager->DepthLayerFourList, min, max, hostAddon, requireWindow: true)) return true;
        if (ListCovers(&manager->DepthLayerFiveList, min, max, hostAddon, requireWindow: true)) return true;
        if (ListCovers(&manager->DepthLayerSixList, min, max, hostAddon, requireWindow: true)) return true;
        if (ListCovers(&manager->DepthLayerSevenList, min, max, hostAddon, requireWindow: true)) return true;
        if (ListCovers(&manager->DepthLayerEightList, min, max, hostAddon, requireWindow: true)) return true;
        if (ListCovers(&manager->DepthLayerNineList, min, max, hostAddon, requireWindow: true)) return true;
        if (ListCovers(&manager->DepthLayerTenList, min, max, hostAddon, requireWindow: true)) return true;
        if (ListCovers(&manager->DepthLayerElevenList, min, max, hostAddon, requireWindow: true)) return true;
        if (ListCovers(&manager->DepthLayerTwelveList, min, max, hostAddon, requireWindow: true)) return true;
        if (ListCovers(&manager->DepthLayerThirteenList, min, max, hostAddon, requireWindow: true)) return true;
        return ListCovers(&manager->FocusedUnitsList, min, max, hostAddon, requireWindow: false);
    }

    private static bool ListCovers(AtkUnitList* list, Vector2 min, Vector2 max, string? hostAddon, bool requireWindow) {
        if (list == null) return false;
        var count = list->Count;
        var entries = list->Entries;
        if (count > entries.Length) count = (ushort)entries.Length;
        for (var i = 0; i < count; i++) {
            var addon = entries[i].Value;
            if (addon == null || !addon->IsVisible) continue;
            if (requireWindow && addon->WindowNode == null) continue;

            var name = addon->NameString;
            if (!string.IsNullOrEmpty(hostAddon) && string.Equals(name, hostAddon, StringComparison.Ordinal))
                continue;

            Bounds bounds;
            if (addon->WindowNode != null)
                addon->GetWindowBounds(&bounds);
            else
                addon->GetRootBounds(&bounds);
            if (bounds.Width <= 1 || bounds.Height <= 1) continue;

            var screen = ImGui.GetIO().DisplaySize;
            if (screen.X > 1f && screen.Y > 1f
                && bounds.Width >= screen.X * 0.85f
                && bounds.Height >= screen.Y * 0.85f)
                continue;

            if (bounds.Pos2.X <= min.X || bounds.Pos1.X >= max.X || bounds.Pos2.Y <= min.Y || bounds.Pos1.Y >= max.Y)
                continue;
            return true;
        }

        return false;
    }

    private static void DrawOutlined(ImFontPtr font, float fontPx, Vector2 pos, float thickness, uint fill, uint edge, string text) {
        var drawList = ImGui.GetBackgroundDrawList();
        ReadOnlySpan<Vector2> offsets = [
            new(-1f, 0f), new(1f, 0f), new(0f, -1f), new(0f, 1f),
            new(-1f, -1f), new(1f, -1f), new(-1f, 1f), new(1f, 1f),
        ];

        foreach (var offset in offsets)
            drawList.AddText(font, fontPx, pos + offset * thickness, edge, text);

        drawList.AddText(font, fontPx, pos, fill, text);
    }

    private static void DrawGlow(ImFontPtr font, float fontPx, Vector2 pos, Vector2 textSize, string text, uint color, float fade) {
        ReadOnlySpan<float> scales = [1.08f, 1.16f];
        ReadOnlySpan<float> alphas = [0.40f, 0.18f];
        var drawList = ImGui.GetBackgroundDrawList();
        for (var i = 0; i < scales.Length; i++) {
            var glowPx = fontPx * scales[i];
            var glowSize = Measure(font, glowPx, text);
            var glowPos = pos + (textSize - glowSize) * 0.5f;
            drawList.AddText(font, glowPx, glowPos, WithAlpha(color, alphas[i] * fade), text);
        }
    }

    private static void DrawChangeArrow(Vector2 pos, Vector2 textSize, float fontPx, bool onLeft, int direction, uint color, float fade) {
        var height = MathF.Max(6f, fontPx * 0.42f);
        var width = height * 0.85f;
        var gap = MathF.Max(2f, fontPx * 0.14f);
        var midY = pos.Y + textSize.Y * 0.5f;
        var centerX = onLeft
            ? pos.X - gap - width * 0.5f
            : pos.X + textSize.X + gap + width * 0.5f;
        var top = midY - height * 0.5f;
        var bottom = midY + height * 0.5f;
        var left = centerX - width * 0.5f;
        var right = centerX + width * 0.5f;
        Vector2 tip;
        Vector2 baseLeft;
        Vector2 baseRight;
        if (direction > 0) {
            tip = new Vector2(centerX, top);
            baseLeft = new Vector2(left, bottom);
            baseRight = new Vector2(right, bottom);
        } else {
            tip = new Vector2(centerX, bottom);
            baseLeft = new Vector2(left, top);
            baseRight = new Vector2(right, top);
        }

        ImGui.GetBackgroundDrawList().AddTriangleFilled(tip, baseLeft, baseRight, WithAlpha(color, fade));
    }

    private static uint FlashColor(int direction) {
        return direction > 0
            ? ImGui.ColorConvertFloat4ToU32(new Vector4(140f / 255f, 255f / 255f, 170f / 255f, 1f))
            : ImGui.ColorConvertFloat4ToU32(new Vector4(255f / 255f, 140f / 255f, 140f / 255f, 1f));
    }

    private static uint LerpColor(uint from, uint to, float amount) {
        var start = ImGui.ColorConvertU32ToFloat4(from);
        var end = ImGui.ColorConvertU32ToFloat4(to);
        return ImGui.ColorConvertFloat4ToU32(start + (end - start) * amount);
    }

    private static uint WithAlpha(uint color, float alpha) {
        var unpacked = ImGui.ColorConvertU32ToFloat4(color);
        unpacked.W = alpha;
        return ImGui.ColorConvertFloat4ToU32(unpacked);
    }

    private static AtkTextNode* FindText(AtkResNode* node, string name) {
        AtkTextNode* found = null;
        var best = 0;
        Visit(node, name, ref found, ref best);
        return found;
    }

    private static void Visit(AtkResNode* node, string name, ref AtkTextNode* found, ref int best) {
        if (node == null || !node->IsVisible()) return;

        if (node->GetNodeType() == NodeType.Text) {
            var textNode = node->GetAsAtkTextNode();
            if (textNode != null) {
                var score = MatchScore(ReadText(textNode), name);
                if (score > best) {
                    found = textNode;
                    best = score;
                }
            }
        }

        if (node->GetNodeType() == NodeType.Component) {
            var component = node->GetComponent();
            if (component != null && component->UldManager.NodeList != null) {
                var list = component->UldManager.NodeList;
                var count = component->UldManager.NodeListCount;
                for (var i = 0; i < count; i++)
                    Visit(list[i], name, ref found, ref best);
            }
        }

        for (var child = node->ChildNode; child != null; child = child->PrevSiblingNode)
            Visit(child, name, ref found, ref best);
    }

    private static string ReadCompanyTag(IGameObject actor) {
        if (actor.Address == nint.Zero) return string.Empty;
        var gameObject = (GameObject*)actor.Address;
        if (gameObject->ObjectKind != ObjectKind.Pc) return string.Empty;

        var tag = ((Character*)gameObject)->FreeCompanyTagString.Trim('\0').Trim();
        return tag.Length is >= 1 and <= 8 ? tag : string.Empty;
    }

    private static float CompanyTagOverhang(AtkResNode* root, AtkTextNode* nameNode, string fcTag) {
        Bounds nameBounds;
        ((AtkResNode*)nameNode)->GetBounds(&nameBounds);
        var nameRight = nameBounds.Pos1.X + DrawnNameWidth((AtkResNode*)nameNode, nameBounds);
        var overhang = 0f;
        ConsiderCompanyTag(root, nameNode, nameBounds, nameRight, fcTag, ref overhang);
        return overhang;
    }

    private static void ConsiderCompanyTag(
        AtkResNode* node,
        AtkTextNode* nameNode,
        Bounds nameBounds,
        float nameRight,
        string fcTag,
        ref float overhang) {
        if (node == null || !node->IsVisible()) return;

        if (node->GetNodeType() == NodeType.Text) {
            var textNode = node->GetAsAtkTextNode();
            if (textNode != null && textNode != nameNode && IsCompanyTag(ReadText(textNode), fcTag)) {
                Bounds tagBounds;
                node->GetBounds(&tagBounds);
                var sameLine = tagBounds.Pos2.Y > nameBounds.Pos1.Y && tagBounds.Pos1.Y < nameBounds.Pos2.Y;
                var besideName = tagBounds.Pos1.X > nameBounds.Pos1.X && tagBounds.Pos1.X <= nameRight + 80f;
                if (sameLine && besideName) {
                    var tagRight = tagBounds.Pos1.X + DrawnNameWidth(node, tagBounds);
                    overhang = MathF.Max(overhang, tagRight - nameRight);
                }
            }
        }

        if (node->GetNodeType() == NodeType.Component) {
            var component = node->GetComponent();
            if (component != null && component->UldManager.NodeList != null) {
                var list = component->UldManager.NodeList;
                var count = component->UldManager.NodeListCount;
                for (var i = 0; i < count; i++)
                    ConsiderCompanyTag(list[i], nameNode, nameBounds, nameRight, fcTag, ref overhang);
            }
        }

        for (var child = node->ChildNode; child != null; child = child->PrevSiblingNode)
            ConsiderCompanyTag(child, nameNode, nameBounds, nameRight, fcTag, ref overhang);
    }

    private static bool IsCompanyTag(string? text, string fcTag) {
        var plain = PlainName(text).Trim();
        if (plain.Length is < 1 or > 12) return false;
        if (plain.Contains('«') && plain.Contains('»')) return true;
        if (plain.Contains('《') && plain.Contains('》')) return true;
        if (plain.Contains('<') && plain.Contains('>')) return true;
        if (fcTag.Length == 0) return false;

        var inner = plain.Trim('«', '»', '《', '》', '<', '>', ' ');
        return inner.Equals(fcTag, StringComparison.OrdinalIgnoreCase);
    }

    private static bool IsRowVisible(AtkTextNode* nameNode, AtkResNode* rowNode, AtkResNode* castBar, AtkTextNode* castName) {
        if (rowNode != null && !rowNode->IsVisible()) return false;
        if (nameNode != null && nameNode->IsVisible()) return true;
        return IsCasting(castBar, castName);
    }

    private static bool IsCasting(AtkResNode* castBar, AtkTextNode* castName) {
        if (castBar != null && castBar->IsVisible()) return true;
        return castName != null && castName->IsVisible();
    }

    private string?[] ResolvePartyNames(AddonPartyList* addon, int memberCount) {
        var resolved = new string?[memberCount];
        var members = addon->PartyMembers;
        var claimed = new bool[Math.Max(Service.PartyList.Length, 0)];

        for (var i = 0; i < memberCount; i++) {
            var member = members[i];
            if (member.Name == null || !IsRowVisible(member.Name, member.NameAndBarsContainer, (AtkResNode*)member.CastingProgressBar, member.CastingActionName))
                continue;

            var visible = VisibleRowName(member.Name, member.CastingActionName);
            if (visible.Length == 0) continue;
            if (!TryMatchPartyMember(visible, claimed, out var memberIndex, out var memberName)) continue;

            resolved[i] = memberName;
            claimed[memberIndex] = true;
            castRowNames[i] = memberName;
        }

        List<int>? status = null;
        for (var i = 0; i < memberCount; i++) {
            if (resolved[i] != null) continue;
            var member = members[i];
            if (member.Name == null || !IsRowVisible(member.Name, member.NameAndBarsContainer, (AtkResNode*)member.CastingProgressBar, member.CastingActionName))
                continue;
            (status ??= []).Add(i);
        }

        if (status == null) return resolved;

        if (status.Count == 1) {
            var slot = status[0];
            castRowNames.TryGetValue(slot, out var remembered);
            if (TrySingleUnclaimed(claimed, remembered, out var memberName) || TrySoloPlayer(out memberName)) {
                resolved[slot] = memberName;
                castRowNames[slot] = memberName;
            }
        } else {
            foreach (var slot in status) {
                if (!castRowNames.TryGetValue(slot, out var remembered)) continue;
                if (!TryMatchPartyMember(remembered, claimed, out var memberIndex, out var memberName)) continue;
                resolved[slot] = memberName;
                claimed[memberIndex] = true;
            }
        }

        return resolved;
    }

    private string TrustRowName(AtkTextNode* nameNode, AtkTextNode* castName, int slot) {
        var visible = VisibleRowName(nameNode, castName);
        if (visible.Length > 0) {
            if (!castRowNames.TryGetValue(slot, out var remembered) || MatchScore(visible, remembered) > 0) {
                castRowNames[slot] = visible;
                return visible;
            }

            return remembered;
        }

        return castRowNames.TryGetValue(slot, out var saved) ? saved : string.Empty;
    }

    private static string VisibleRowName(AtkTextNode* nameNode, AtkTextNode* castName) {
        var written = ReadText(nameNode);
        var writtenName = PlainName(written);
        if (writtenName.Length == 0) return string.Empty;
        if (IsSpellText(writtenName, PlainName(ReadText(castName)))) return string.Empty;
        return written;
    }

    private static bool TryMatchPartyMember(string rowName, bool[] claimed, out int memberIndex, out string memberName) {
        memberIndex = -1;
        memberName = string.Empty;
        var best = 0;
        for (var i = 0; i < Service.PartyList.Length && i < claimed.Length; i++) {
            if (claimed[i]) continue;
            var member = Service.PartyList[i];
            if (member == null) continue;
            var name = member.Name.ToString() ?? string.Empty;
            var score = MatchScore(rowName, name);
            if (score <= best) continue;
            best = score;
            memberIndex = i;
            memberName = name;
        }

        return memberIndex >= 0;
    }

    private static bool TrySingleUnclaimed(bool[] claimed, string? remembered, out string memberName) {
        memberName = string.Empty;
        var onlyName = string.Empty;
        var count = 0;
        var rememberedScore = 0;
        var rememberedName = string.Empty;
        for (var i = 0; i < Service.PartyList.Length && i < claimed.Length; i++) {
            if (claimed[i]) continue;
            var member = Service.PartyList[i];
            if (member == null) continue;
            var name = member.Name.ToString() ?? string.Empty;
            if (string.IsNullOrWhiteSpace(name)) continue;
            count++;
            onlyName = name;
            if (string.IsNullOrWhiteSpace(remembered)) continue;
            var score = MatchScore(remembered, name);
            if (score <= rememberedScore) continue;
            rememberedScore = score;
            rememberedName = name;
        }

        if (count == 1) {
            memberName = onlyName;
            return true;
        }

        if (rememberedScore > 0) {
            memberName = rememberedName;
            return true;
        }

        return false;
    }

    private static bool TrySoloPlayer(out string playerName) {
        playerName = string.Empty;
        for (var i = 0; i < Service.PartyList.Length; i++) {
            var member = Service.PartyList[i];
            if (member != null && !string.IsNullOrWhiteSpace(member.Name.ToString())) return false;
        }

        var player = Service.Objects.LocalPlayer;
        if (player == null) return false;
        playerName = player.Name.ToString() ?? string.Empty;
        return !string.IsNullOrWhiteSpace(playerName);
    }

    private void PruneCastRowNames(int partyCount, int trustCount) {
        List<int>? stale = null;
        foreach (var key in castRowNames.Keys) {
            var live = key < 32 ? key < partyCount : key - 32 < trustCount;
            if (!live) (stale ??= []).Add(key);
        }

        if (stale == null) return;
        foreach (var key in stale)
            castRowNames.Remove(key);
    }

    private static bool IsSpellText(string written, string spell) {
        if (spell.Length == 0 || written.Length == 0) return false;
        if (written.Equals(spell, StringComparison.OrdinalIgnoreCase)) return true;
        if (written.Length >= 3 && spell.StartsWith(written, StringComparison.OrdinalIgnoreCase)) return true;
        return spell.Length >= 3 && written.StartsWith(spell, StringComparison.OrdinalIgnoreCase);
    }

    private static AtkResNode* RowAnchor(AtkResNode* nameNode, AtkResNode* castName, AtkResNode* castBar) {
        if (HasUsableBounds(nameNode)) return nameNode;
        if (HasUsableBounds(castName)) return castName;
        if (HasUsableBounds(castBar)) return castBar;
        return nameNode;
    }

    private static bool HasUsableBounds(AtkResNode* node) {
        if (node == null) return false;
        Bounds bounds;
        node->GetBounds(&bounds);
        return bounds.Width > 1 && bounds.Height > 1;
    }

    private static string ReadText(AtkTextNode* node) {
        if (node == null) return string.Empty;
        return node->NodeText.ToString()?.Trim() ?? string.Empty;
    }

    private static string PlainName(string? text) {
        if (string.IsNullOrEmpty(text)) return string.Empty;
        var start = 0;
        while (start < text.Length && (text[start] == '\0' || text[start] >= '\uE000'))
            start++;

        var end = start;
        while (end < text.Length && text[end] != '\0' && text[end] < '\uE000')
            end++;

        return text[start..end].Trim();
    }

    private static uint ToColor(ByteColor color) {
        var alpha = color.A == 0 ? 1f : color.A / 255f;
        return ImGui.ColorConvertFloat4ToU32(new Vector4(color.R / 255f, color.G / 255f, color.B / 255f, alpha));
    }

    private static uint ToEdge(ByteColor color) {
        if (color.A == 0)
            color = new ByteColor { R = 0, G = 0, B = 0, A = 255 };
        return ToColor(color);
    }

    private static uint Dim(uint packed) {
        var color = ImGui.ColorConvertU32ToFloat4(packed);
        color.W *= 0.45f;
        return ImGui.ColorConvertFloat4ToU32(color);
    }

    private sealed class HeightMemory {
        public float Centimeters;
        public double ChangedAt;
        public double SeenAt;
        public double SampledAt;
        public float Energy;
        public int Direction;
    }

    private readonly struct ActiveFlash {
        public ActiveFlash(int direction, float fade) {
            Direction = direction;
            Fade = fade;
        }

        public int Direction { get; }
        public float Fade { get; }
        public bool Active => Direction != 0 && Fade > 0.001f;
    }
}
