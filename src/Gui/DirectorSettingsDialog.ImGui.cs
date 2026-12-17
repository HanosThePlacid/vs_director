using System.Globalization;
using System.Numerics;
using System.Reflection;
using ImGuiNET;
using Vintagestory.API.Config;
using VSDirector.Networking;

namespace VSDirector.Gui;

internal sealed partial class DirectorSettingsDialog
{
    private string categorySearch = string.Empty;
    private string outlineSearch = string.Empty;
    private bool permissionsExpanded;
    private bool resetFieldsScroll;

    protected override void PrepareWindow() => DirectorImGuiBrowser.SettingsWindow();

    protected override bool OnDraw()
    {
        using var spacing = DirectorImGuiBrowser.Use();
        NormalizePage();
        DrawHeader();
        ImGui.Separator();
        float footerHeight = DirectorImGuiLayout.ButtonRowsHeight(
            new[] { "config-reload", "settings-defaults", "cancel", "settings-apply", "settings-ok" }
                .Select(key => Lang.Get("vsdirector:" + key)));
        ImGui.BeginChild("settings-content", new Vector2(0, Math.Max(1, ImGui.GetContentRegionAvail().Y - footerHeight)), false);
        DrawCategoryNavigation();
        ImGui.BeginChild("settings-fields", Vector2.Zero, false);
        if (resetFieldsScroll) { ImGui.SetScrollY(0); resetFieldsScroll = false; }
        DrawCategories();
        if (status.Length > 0) { ImGui.Spacing(); ImGui.TextWrapped(status); }
        ImGui.EndChild();
        ImGui.EndChild();
        ImGui.Separator();
        DrawFooter();
        return true;
    }

    private void DrawHeader()
    {
        ImGui.SetNextItemWidth(-ImGui.GetFrameHeight() - ImGui.GetStyle().ItemSpacing.X);
        if (ImGui.InputTextWithHint("##settings-search", Lang.Get("vsdirector:settings-search"), ref categorySearch, 128)) resetFieldsScroll = true;
        ImGui.SameLine();
        ImGui.TextDisabled("(?)");
        if (ImGui.IsItemHovered()) DirectorImGuiTooltip.Show(Lang.Get("vsdirector:settings-scope"));
    }

    private static string CategoryLabel(SettingsPage target)
    {
        string code = target == SettingsPage.Experimental ? "experimental-features" : target.ToString().ToLowerInvariant();
        return Lang.Get("vsdirector:settings-" + code);
    }

    private void SelectCategory(SettingsPage target)
    {
        page = target;
        categorySearch = string.Empty;
        resetFieldsScroll = true;
    }

    private void DrawCategoryNavigation()
    {
        var pages = Enum.GetValues<SettingsPage>().Where(IsPageAvailable).ToArray();
        DirectorImGuiBrowser.Categories(pages, page, CategoryLabel, CategoryIcon, SelectCategory);
    }

    private static string CategoryIcon(SettingsPage target) => target switch
    {
        SettingsPage.Replay => "movie", SettingsPage.Offscreen or SettingsPage.Recording => "camera",
        SettingsPage.Interface => "layout-grid", SettingsPage.Accessibility => "eye",
        SettingsPage.Permissions => "users", _ => "adjustments"
    };

    private void DrawCategories()
    {
        bool searching = !string.IsNullOrWhiteSpace(categorySearch);
        bool showingPermissions = false;
        int visible = 0;
        foreach (SettingsPage target in Enum.GetValues<SettingsPage>())
        {
            if (!IsPageAvailable(target) || (!searching && target != page)) continue;
            string label = CategoryLabel(target);
            bool categoryMatch = MatchesSearch(label);
            if (target == SettingsPage.Permissions)
            {
                if (searching && !categoryMatch) continue;
                visible++;
                showingPermissions = true;
                ImGui.PushID((int)target);
                ImGui.SeparatorText(label);
                if (!permissionsExpanded) owner.RequestPermissionMembers();
                DrawPermissions();
                ImGui.PopID();
                continue;
            }
            // Gun camera offsets are tuned; their values stay in the config but are no longer listed.
            var fields = SettingsFields.Where(f => f.Page == target && ShowSetting(target, f.Property)
                && SettingGroup(f.Property) != "guncamera"
                && (categoryMatch || MatchesSearch(Lang.Get("vsdirector:" + f.Label)) || MatchesSearch(f.Property)
                    || MatchesSearch(Lang.Get("vsdirector:settings-section-" + SettingGroup(f.Property))))).ToArray();
            if (searching && fields.Length == 0) continue;
            visible++;
            ImGui.PushID((int)target);
            ImGui.TextUnformatted(label);
            foreach (var group in fields.GroupBy(f => SettingGroup(f.Property)))
            {
                ImGui.SeparatorText(Lang.Get("vsdirector:settings-section-" + group.Key));
                foreach (SettingField field in group) DrawSetting(field.Property, Lang.Get("vsdirector:" + field.Label));
            }
            if (target is SettingsPage.Offscreen or SettingsPage.Recording)
            {
                ImGui.BeginDisabled(ffmpegTestRunning);
                if (ImGui.Button(Lang.Get(ffmpegTestRunning ? "vsdirector:settings-ffmpeg-testing" : "vsdirector:settings-test-ffmpeg-short"))) TestFfmpeg();
                ImGui.EndDisabled();
                if (ImGui.Button(Lang.Get("vsdirector:settings-download-ffmpeg"))) OpenFfmpegDownload();
            }
            if (target == SettingsPage.Accessibility && draft.EnableModelOutlines && !searching
                && owner.HasPermission(DirectorPermission.ModelOutlines)) DrawOutlineEntities();
            if (target == SettingsPage.Interface && ImGui.Button(Lang.Get("vsdirector:head-settings"))) owner.OpenHeadTrackingSettings();
            ImGui.Spacing();
            ImGui.PopID();
        }
        permissionsExpanded = showingPermissions;
        if (visible == 0) ImGui.TextDisabled(Lang.Get("vsdirector:settings-search-empty"));
    }

    private bool MatchesSearch(string text) => string.IsNullOrWhiteSpace(categorySearch)
        || text.Contains(categorySearch.Trim(), StringComparison.OrdinalIgnoreCase);

    private void DrawSetting(string name, string label)
    {
        PropertyInfo property = typeof(DirectorConfig).GetProperty(name)
            ?? throw new InvalidOperationException("Unknown Director setting: " + name);
        object? value = property.GetValue(draft);
        Type type = property.PropertyType;
        void Set(object next) => property.SetValue(draft, next);

        ImGui.PushID(name);
        bool inlineValue = type != typeof(string) && ImGui.GetContentRegionAvail().X >= 300 * DirectorImGuiTheme.Scale;
        float labelWidth = ImGui.GetContentRegionAvail().X * .44f;
        bool valueTable = inlineValue && ImGui.BeginTable("setting", 2,
            ImGuiTableFlags.SizingStretchProp | ImGuiTableFlags.NoSavedSettings | ImGuiTableFlags.NoPadOuterX);
        if (valueTable)
        {
            ImGui.TableSetupColumn("label", ImGuiTableColumnFlags.WidthFixed, labelWidth);
            ImGui.TableSetupColumn("value", ImGuiTableColumnFlags.WidthStretch);
            ImGui.TableNextColumn();
            ImGui.AlignTextToFramePadding();
            ImGui.TextWrapped(label);
            ImGui.TableNextColumn();
            label = "##value";
            ImGui.SetNextItemWidth(-1);
        }
        else if (type != typeof(bool))
        {
            ImGui.TextWrapped(label);
            label = "##value";
            ImGui.SetNextItemWidth(-1);
        }
        if (name is "ReplayOutputDirectory" or "RecordingOutputDirectory" or "OffscreenOutputDirectory")
        {
            string text = (string?)value ?? string.Empty;
            ImGui.SetNextItemWidth(-1);
            if (ImGui.InputText(label, ref text, 2048)) Set(text);
            if (name == "ReplayOutputDirectory") ImGui.TextWrapped(Lang.Get("vsdirector:replay-directory-help", owner.ReplayDirectory));
        }
        else if (name == "ModelOutlineColor")
        {
            Vector4 color = ParseColor((string?)value);
            if (ImGui.ColorEdit4(label, ref color, ImGuiColorEditFlags.InputRGB | ImGuiColorEditFlags.AlphaPreviewHalf)) Set(FormatColor(color));
        }
        else if (name == "ModelOutlineThickness")
        {
            double thickness = Convert.ToDouble(value, CultureInfo.InvariantCulture);
            if (DirectorImGuiNumeric.Double(label, ref thickness, .1f, .5, 16, "%.1f")) Set(Convert.ChangeType(thickness, type, CultureInfo.InvariantCulture)!);
        }
        else if (type == typeof(bool))
        {
            bool enabled = (bool)value!;
            bool changed = ImGui.Checkbox("##value", ref enabled);
            if (!valueTable)
            {
                ImGui.SameLine(); ImGui.TextWrapped(label);
                if (ImGui.IsItemClicked()) { enabled = !enabled; changed = true; }
            }
            if (changed) Set(enabled);
        }
        else if (type.IsEnum)
        {
            string current = value?.ToString() ?? string.Empty;
            if (ImGui.BeginCombo(label, SettingOption(name, current)))
            {
                foreach (string option in Enum.GetNames(type))
                {
                    bool selected = option == current;
                    if (ImGui.Selectable(SettingOption(name, option), selected)) Set(Enum.Parse(type, option));
                    if (selected) ImGui.SetItemDefaultFocus();
                }
                ImGui.EndCombo();
            }
        }
        else if (type == typeof(string))
        {
            string text = (string?)value ?? string.Empty;
            if (name == "FfmpegVideoPreset")
            {
                string[] presets = ["ultrafast", "superfast", "veryfast", "faster", "fast", "medium", "slow", "slower", "veryslow"];
                if (ImGui.BeginCombo(label, text))
                {
                    foreach (string option in presets) if (ImGui.Selectable(option, option == text)) Set(option);
                    ImGui.EndCombo();
                }
            }
            else
            {
                ImGuiInputTextFlags flags = name == "ObsWebSocketPassword" ? ImGuiInputTextFlags.Password : ImGuiInputTextFlags.None;
                if (ImGui.InputText(label, ref text, 2048, flags)) Set(text);
            }
        }
        else
        {
            double number = Convert.ToDouble(value, CultureInfo.InvariantCulture);
            bool integer = type == typeof(int) || type == typeof(long) || type == typeof(short);
            bool changed = DirectorImGuiNumeric.Double(label, ref number, integer ? 1 : name.StartsWith("GunCamera", StringComparison.Ordinal) ? .005f : .1f,
                integer ? int.MinValue : 0, integer ? int.MaxValue : 0, integer ? "%.0f" : "%.3f");
            if (changed)
            {
                if (integer) number = Math.Round(number);
                try { Set(Convert.ChangeType(number, type, CultureInfo.InvariantCulture)!); }
                catch (OverflowException) { status = Lang.Get("vsdirector:invalid-number"); }
            }
        }
        if (valueTable) ImGui.EndTable();
        ImGui.PopID();
    }

    private void DrawOutlineEntities()
    {
        if (outlineEntityValues.Length == 0) BuildOutlineEntityOptions();
        ImGui.Separator();
        ImGui.Text(Lang.Get("vsdirector:settings-outline-entities"));

        // Keep selected models compact and removable. The name is plain label
        // text; only the close icon is a button.
        string? removeCode = null;
        float availableWidth = Math.Max(1, ImGui.GetContentRegionAvail().X);
        float lineWidth = 0f;
        float itemSpacing = ImGui.GetStyle().ItemSpacing.X;
        float closeWidth = ImGui.CalcTextSize(DirectorImGuiIcons.Get("close")).X
            + ImGui.GetStyle().FramePadding.X * 2f;
        float maxLabelWidth = Math.Clamp(availableWidth * .42f, 96f, 280f);
        maxLabelWidth = Math.Min(maxLabelWidth, Math.Max(32f, availableWidth - closeWidth - itemSpacing));
        foreach (string code in draft.ModelOutlineEntityCodes.ToArray())
        {
            int index = Array.FindIndex(outlineEntityValues,
                value => string.Equals(value, code, StringComparison.OrdinalIgnoreCase));
            string label = index >= 0 ? outlineEntityNames[index] : code;
            string displayLabel = EllipsizeOutlineLabel(label, maxLabelWidth);
            string closeIcon = DirectorImGuiIcons.Get("close");
            float tagWidth = ImGui.CalcTextSize(displayLabel).X + itemSpacing + closeWidth;
            if (lineWidth > 0 && lineWidth + itemSpacing + tagWidth > availableWidth)
            {
                ImGui.NewLine();
                lineWidth = 0f;
            }
            if (lineWidth > 0) ImGui.SameLine();
            ImGui.BeginGroup();
            ImGui.AlignTextToFramePadding();
            ImGui.TextUnformatted(displayLabel);
            ImGui.SameLine(0, itemSpacing);
            if (ImGui.SmallButton(closeIcon + "##outline-remove-" + code)) removeCode = code;
            ImGui.EndGroup();
            lineWidth += tagWidth + (lineWidth > 0 ? itemSpacing : 0);
        }
        if (draft.ModelOutlineEntityCodes.Count > 0) ImGui.Spacing();

        ImGui.SetNextItemWidth(-1);
        ImGui.InputTextWithHint("##outline-search", Lang.Get("vsdirector:settings-entity-search"), ref outlineSearch, 128);
        string query = outlineSearch.Trim();
        if (query.Length > 0)
        {
            int[] matches = Enumerable.Range(0, outlineEntityValues.Length)
                .Where(i => !draft.ModelOutlineEntityCodes.Contains(outlineEntityValues[i], StringComparer.OrdinalIgnoreCase)
                    && (outlineEntityValues[i].Contains(query, StringComparison.OrdinalIgnoreCase)
                        || outlineEntityNames[i].Contains(query, StringComparison.OrdinalIgnoreCase)))
                .ToArray();
            if (matches.Length > 0)
            {
                float rowHeight = ImGui.GetFrameHeightWithSpacing();
                float popupHeight = Math.Min(180, rowHeight * matches.Length + ImGui.GetStyle().WindowPadding.Y * 2);
                bool drawResults = ImGui.BeginChild("outline-search-results", new Vector2(0, popupHeight), true);
                if (drawResults)
                {
                    foreach (int index in matches)
                    {
                        string optionLabel = EllipsizeOutlineLabel(outlineEntityNames[index], availableWidth - 16f);
                        if (ImGui.Selectable(optionLabel + "##outline-option-" + index))
                        {
                            draft.ModelOutlineEntityCodes.Add(outlineEntityValues[index]);
                            outlineSearch = string.Empty;
                            break;
                        }
                    }
                }
                ImGui.EndChild();
            }
            else ImGui.TextDisabled(Lang.Get("vsdirector:scene-empty"));
        }

        if (removeCode is not null)
            draft.ModelOutlineEntityCodes.RemoveAll(c => string.Equals(c, removeCode, StringComparison.OrdinalIgnoreCase));
    }

    private static string EllipsizeOutlineLabel(string text, float maxWidth)
    {
        string value = text.Trim();
        if (value.Length == 0 || ImGui.CalcTextSize(value).X <= maxWidth) return value;
        if (maxWidth <= ImGui.CalcTextSize("…").X) return "…";

        for (int length = value.Length - 1; length > 0; length--)
        {
            string candidate = value[..length] + "…";
            if (ImGui.CalcTextSize(candidate).X <= maxWidth) return candidate;
        }
        return "…";
    }

    private void DrawPermissions()
    {
        if (permissionMember is { } member)
        {
            if (ImGui.Button(Lang.Get("vsdirector:back"))) { permissionMember = null; return; }
            ImGui.SameLine();
            ImGui.Text(member.PlayerName);
            DirectorPermission inherited = DirectorPermissions.Sanitize(member.InheritedMask) | DirectorPermissions.DefaultPlayerPermissions;
            foreach (DirectorPermissionDefinition definition in DirectorPermissions.Definitions)
            {
                bool inheritedFlag = (inherited & definition.Permission) != 0;
                bool enabled = (permissionDraftMask & definition.Permission) != 0 || inheritedFlag;
                ImGui.BeginDisabled(inheritedFlag);
                if (ImGui.Checkbox(Lang.Get(definition.NameLanguageKey) + (inheritedFlag ? " · " + Lang.Get("vsdirector:permissions-inherited") : ""), ref enabled)
                    && !inheritedFlag)
                {
                    if (enabled) permissionDraftMask |= definition.Permission;
                    else permissionDraftMask &= ~definition.Permission;
                }
                ImGui.EndDisabled();
                ImGui.TextWrapped(Lang.Get(definition.DescriptionLanguageKey));
            }
            if (ImGui.Button(Lang.Get("vsdirector:settings-apply"))) SavePermissions();
            return;
        }

        ImGui.TextWrapped(Lang.Get("vsdirector:permissions-members-note"));
        foreach (DirectorPermissionMemberDto item in owner.PermissionMembers)
        {
            ImGui.Separator();
            ImGui.Text(item.PlayerName + (item.Online ? "  ●" : ""));
            ImGui.SameLine();
            if (item.IsAdmin) ImGui.TextDisabled(Lang.Get("vsdirector:permissions-admin"));
            else if (ImGui.SmallButton(Lang.Get("vsdirector:permissions-settings") + "##" + item.PlayerUid))
            {
                permissionMember = item;
                permissionDraftMask = DirectorPermissions.Sanitize(item.AssignedMask);
            }
            ImGui.TextWrapped(string.Join(" · ", DirectorPermissions.Definitions.Where(d => (DirectorPermissions.Sanitize(item.PermissionMask) & d.Permission) != 0).Select(d => Lang.Get(d.NameLanguageKey))));
        }
        if (owner.PermissionMembers.Count == 0) ImGui.TextWrapped(Lang.Get("vsdirector:permissions-members-empty"));
        if (ImGui.Button(Lang.Get("vsdirector:permissions-refresh"))) { owner.RequestPermissionMembers(); status = Lang.Get("vsdirector:permissions-refreshing"); }
    }

    private void DrawFooter()
    {
        string[] actions = ["config-reload", "settings-defaults", "cancel", "settings-apply", "settings-ok"];
        float ButtonWidth(string key) => ImGui.CalcTextSize(Lang.Get("vsdirector:" + key)).X + ImGui.GetStyle().FramePadding.X * 2;
        float gap = ImGui.GetStyle().ItemSpacing.X;
        float available = ImGui.GetContentRegionAvail().X - 16 * DirectorImGuiTheme.Scale;
        bool oneRow = actions.Sum(ButtonWidth) + gap * 4 <= available;
        float rightStart = ImGui.GetCursorPosX() + available - actions.Skip(2).Sum(ButtonWidth) - gap * 2;
        if (ImGui.Button(Lang.Get("vsdirector:config-reload"))) Reload();
        FooterSameLine("vsdirector:settings-defaults");
        if (ImGui.Button(Lang.Get("vsdirector:settings-defaults"))) ResetDefaults();
        if (oneRow) { ImGui.SameLine(); ImGui.SetCursorPosX(rightStart); }
        else FooterSameLine("vsdirector:cancel");
        if (ImGui.Button(Lang.Get("vsdirector:cancel"))) { draft = Clone(owner.Config); TryClose(); return; }
        FooterSameLine("vsdirector:settings-apply");
        if (ImGui.Button(Lang.Get("vsdirector:settings-apply"))) Save();
        FooterSameLine("vsdirector:settings-ok");
        using (DirectorImGuiTheme.Button("primary"))
            if (ImGui.Button(Lang.Get("vsdirector:settings-ok")) && Save()) TryClose();
    }

    private static void FooterSameLine(string key)
    {
        float width = ImGui.CalcTextSize(Lang.Get(key)).X + ImGui.GetStyle().FramePadding.X * 2;
        if (ImGui.GetItemRectMax().X + ImGui.GetStyle().ItemSpacing.X + width
            < ImGui.GetWindowPos().X + ImGui.GetWindowContentRegionMax().X) ImGui.SameLine();
    }

    private static Vector4 ParseColor(string? value)
    {
        string hex = (value ?? "#00FF00").Trim().TrimStart('#');
        if (hex.Length == 6) hex += "FF";
        if (uint.TryParse(hex, NumberStyles.HexNumber, CultureInfo.InvariantCulture, out uint packed))
            return new Vector4(((packed >> 24) & 255) / 255f, ((packed >> 16) & 255) / 255f, ((packed >> 8) & 255) / 255f, (packed & 255) / 255f);
        return new Vector4(0, 1, 0, 1);
    }

    private static string FormatColor(Vector4 color)
        => $"#{(int)(Math.Clamp(color.X, 0, 1) * 255):X2}{(int)(Math.Clamp(color.Y, 0, 1) * 255):X2}{(int)(Math.Clamp(color.Z, 0, 1) * 255):X2}{(int)(Math.Clamp(color.W, 0, 1) * 255):X2}";

    private static string SettingGroup(string property) => property switch
    {
        "ObsWebSocketUrl" or "ObsWebSocketPassword" => "obs",
        "FfmpegPath" or "OffscreenEncoder" or "OffscreenVideoQuality" or "OffscreenVideoBitrateKbps" or "FfmpegVideoPreset" => "encoding",
        "OffscreenCaptureDirectorAudio" or "OffscreenMuteOtherObsAudio" or "OffscreenCaptureVoiceModAudio" or "OffscreenAudioAtPlayer" => "audio",
        "ReplayApplyWorldSnapshot" or "ReplayHideUnrecordedTerrain" or "ReplayShowFarTerrain" or "ReplayFoldDimensions" or "ReplayStartCameraAtPlayer" or "ReplaySeekMode" or "ReplaySeekNearRadiusChunks" or "ReplayFastSeek" or "ReplaySkipFarmlandData" or "ReplayStrictSurfaceOnly" or "ReplayDebugOverlay" or "ReplayPlayerChunkRadius" or "ReplaySurfaceChunksOnly" or "ReplaySeekCaveRadiusChunks" or "ReplaySeekDynamicScope" or "ReplaySpawnGhostActors" or "ReplayWorldOperationsPerFrame" or "ReplayExportWarmupFrames" or "ReplayFreeCameraSpeed" or "ReplayFreeCameraMouseSensitivity" or "LockInputDuringReplay" => "playback",
        "ReplayCaptureWorld" or "ReplayIncludeNonCreatures" or "ReplayPauseWorld" or "ReplayTerrainCapture" or "ReplaySnapshotRadiusChunks" or "ReplayCaptureParticles" or "ReplayCaptureButterflies" or "ReplayTrimHiddenTerrain" or "ReplayCaptureSounds" or "ReplayCaptureVoiceModAudio" or "ReplayEntityStateRate" or "ReplayMaxWorldEvents" => "world",
        "AutoRecordReplay" or "ReplaySegmentMinutes" or "ReplayQuickMode" or "ReplaySampleRate" or "ReplayMaxActors" or "ReplayCompression" => "capture",
        "ReplayOutputDirectory" => "storage",
        _ when property.StartsWith("GunCamera", StringComparison.Ordinal) => "guncamera",
        "EnableModelOutlines" or "ModelOutlineColor" or "ModelOutlineThickness" or "ModelOutlineThroughObstacles" => "outlines",
        "EnableGreenScreenSupport" or "EnableGreenScreenSky" or "GreenScreenSkyHideClouds" => "greenscreen",
        _ => "general"
    };

    private bool ShowSetting(SettingsPage target, string property)
    {
        if (target == SettingsPage.Replay)
        {
            if (SettingGroup(property) == "storage") return true;
            if (SettingGroup(property) == "playback" || property == "ReplayQuickMode") return owner.HasPermission(DirectorPermission.ReplayPlayback);
            return owner.HasPermission(DirectorPermission.ReplayCapture);
        }
        bool ffmpeg = draft.LiveOffscreenBackend == DirectorLiveOffscreenBackend.Ffmpeg;
        return property switch
        {
            "OffscreenEncoder" or "OffscreenVideoQuality" or "OffscreenVideoBitrateKbps" or "FfmpegVideoPreset" => ffmpeg,
            "OffscreenCaptureDirectorAudio" or "OffscreenMuteOtherObsAudio" or "OffscreenAudioAtPlayer" => !ffmpeg,
            "EnableModelOutlines" => owner.HasPermission(DirectorPermission.ModelOutlines),
            "ModelOutlineColor" or "ModelOutlineThickness" => draft.EnableModelOutlines && owner.HasPermission(DirectorPermission.ModelOutlines),
            "ModelOutlineThroughObstacles" => draft.EnableModelOutlines && owner.HasPermission(DirectorPermission.ModelOutlines | DirectorPermission.ThroughWallOutlines),
            "EnableGreenScreenSky" => draft.EnableGreenScreenSupport,
            "GreenScreenSkyHideClouds" => draft.EnableGreenScreenSupport && draft.EnableGreenScreenSky,
            _ => true
        };
    }

    private static string SettingOption(string property, string value) => property switch
    {
        "LiveOffscreenBackend" => Lang.Get("vsdirector:offscreen-backend-" + value.ToLowerInvariant()),
        "ReplayCompression" => Lang.Get("vsdirector:replay-compression-" + value.ToLowerInvariant()),
        "ReplayTerrainCapture" => Lang.Get("vsdirector:terrain-capture-" + value.ToLowerInvariant()),
        "ReplaySeekMode" => Lang.Get("vsdirector:seek-mode-" + value.ToLowerInvariant()),
        "OffscreenEncoder" when value.Equals("Auto", StringComparison.OrdinalIgnoreCase) => Lang.Get("vsdirector:offscreen-encoder-auto"),
        _ => value
    };

    private sealed record SettingField(SettingsPage Page, string Property, string Label);
    private static readonly SettingField[] SettingsFields =
    [
        new(SettingsPage.Replay, "ReplayOutputDirectory", "replay-output-directory"),
        new(SettingsPage.Recording, "RecordingFrameRate", "record-fps"), new(SettingsPage.Recording, "RecordingOutputDirectory", "record-output"), new(SettingsPage.Recording, "LockInputWhileRecording", "record-lock-input"), new(SettingsPage.Recording, "RecordReplayWithVideo", "record-take-replay"), new(SettingsPage.Recording, "ObsWebSocketUrl", "record-obs-url"), new(SettingsPage.Recording, "ObsWebSocketPassword", "record-obs-password"), new(SettingsPage.Recording, "FfmpegPath", "record-ffmpeg"),
        new(SettingsPage.Replay, "AutoRecordReplay", "settings-auto-replay"), new(SettingsPage.Replay, "ReplaySegmentMinutes", "settings-replay-segment"), new(SettingsPage.Replay, "ReplayQuickMode", "settings-quick-mode"), new(SettingsPage.Replay, "ReplaySampleRate", "settings-replay-rate"), new(SettingsPage.Replay, "ReplayMaxActors", "settings-max-actors"), new(SettingsPage.Replay, "ReplayCaptureWorld", "settings-capture-world"), new(SettingsPage.Replay, "ReplayIncludeNonCreatures", "settings-noncreatures"), new(SettingsPage.Replay, "ReplayPauseWorld", "settings-pause-world"), new(SettingsPage.Replay, "ReplayTerrainCapture", "settings-terrain-capture"), new(SettingsPage.Replay, "ReplaySnapshotRadiusChunks", "settings-snapshot-radius"), new(SettingsPage.Replay, "ReplayCompression", "settings-replay-compression"), new(SettingsPage.Replay, "ReplayCaptureParticles", "settings-particles"), new(SettingsPage.Replay, "ReplayCaptureButterflies", "settings-butterflies"), new(SettingsPage.Replay, "ReplayTrimHiddenTerrain", "settings-trim-terrain"), new(SettingsPage.Replay, "ReplayCaptureSounds", "settings-sounds"), new(SettingsPage.Replay, "ReplayCaptureVoiceModAudio", "settings-voice-replay"), new(SettingsPage.Replay, "ReplayEntityStateRate", "settings-state-rate"), new(SettingsPage.Replay, "ReplayMaxWorldEvents", "settings-max-events"), new(SettingsPage.Replay, "ReplayApplyWorldSnapshot", "settings-apply-snapshot"), new(SettingsPage.Replay, "ReplayHideUnrecordedTerrain", "settings-hide-unrecorded"), new(SettingsPage.Replay, "ReplayShowFarTerrain", "settings-show-far-terrain"), new(SettingsPage.Replay, "ReplayFoldDimensions", "settings-fold-dimensions"), new(SettingsPage.Replay, "ReplayStartCameraAtPlayer", "settings-start-camera-at-player"), new(SettingsPage.Replay, "ReplaySeekMode", "settings-seek-mode"), new(SettingsPage.Replay, "ReplaySeekNearRadiusChunks", "settings-seek-near-radius"), new(SettingsPage.Replay, "ReplayFastSeek", "settings-fast-seek"), new(SettingsPage.Replay, "ReplaySkipFarmlandData", "settings-skip-farmland"), new(SettingsPage.Replay, "ReplayStrictSurfaceOnly", "settings-strict-surface"), new(SettingsPage.Replay, "ReplayDebugOverlay", "settings-replay-debug-overlay"), new(SettingsPage.Replay, "ReplayPlayerChunkRadius", "settings-player-chunk-radius"), new(SettingsPage.Replay, "ReplaySurfaceChunksOnly", "settings-surface-chunks-only"), new(SettingsPage.Replay, "ReplaySeekDynamicScope", "settings-seek-dynamic"), new(SettingsPage.Replay, "ReplaySeekCaveRadiusChunks", "settings-seek-cave-radius"), new(SettingsPage.Interface, "LiveSpectateShowInventory", "settings-live-spectate-inventory"), new(SettingsPage.Replay, "ReplaySpawnGhostActors", "settings-ghosts"), new(SettingsPage.Replay, "ReplayWorldOperationsPerFrame", "settings-world-ops"), new(SettingsPage.Replay, "ReplayExportWarmupFrames", "settings-warmup"), new(SettingsPage.Replay, "ReplayFreeCameraSpeed", "settings-free-speed"), new(SettingsPage.Replay, "ReplayFreeCameraMouseSensitivity", "settings-mouse-sensitivity"), new(SettingsPage.Replay, "LockInputDuringReplay", "settings-lock-replay"), new(SettingsPage.Replay, "GunCameraBlade40LongPast", "settings-guncamerablade40longpast"), new(SettingsPage.Replay, "GunCameraBlade40LongSide", "settings-guncamerablade40longside"), new(SettingsPage.Replay, "GunCameraBlade40LongHeight", "settings-guncamerablade40longheight"), new(SettingsPage.Replay, "GunCameraBlade40SidearmPast", "settings-guncamerablade40sidearmpast"), new(SettingsPage.Replay, "GunCameraBlade40SidearmSide", "settings-guncamerablade40sidearmside"), new(SettingsPage.Replay, "GunCameraBlade40SidearmHeight", "settings-guncamerablade40sidearmheight"), new(SettingsPage.Replay, "GunCameraBlade40SidearmTopTilt", "settings-guncamerablade40sidearmtoptilt"), new(SettingsPage.Replay, "GunCameraBlade90LongPast", "settings-guncamerablade90longpast"), new(SettingsPage.Replay, "GunCameraBlade90LongSide", "settings-guncamerablade90longside"), new(SettingsPage.Replay, "GunCameraBlade90LongHeight", "settings-guncamerablade90longheight"), new(SettingsPage.Replay, "GunCameraBlade90SidearmPast", "settings-guncamerablade90sidearmpast"), new(SettingsPage.Replay, "GunCameraBlade90SidearmSide", "settings-guncamerablade90sidearmside"), new(SettingsPage.Replay, "GunCameraBlade90SidearmHeight", "settings-guncamerablade90sidearmheight"), new(SettingsPage.Replay, "GunCameraBlade90SidearmTopTilt", "settings-guncamerablade90sidearmtoptilt"), new(SettingsPage.Replay, "GunCameraBlade115LongPast", "settings-guncamerablade115longpast"), new(SettingsPage.Replay, "GunCameraBlade115LongSide", "settings-guncamerablade115longside"), new(SettingsPage.Replay, "GunCameraBlade115LongHeight", "settings-guncamerablade115longheight"), new(SettingsPage.Replay, "GunCameraBlade115SidearmPast", "settings-guncamerablade115sidearmpast"), new(SettingsPage.Replay, "GunCameraBlade115SidearmSide", "settings-guncamerablade115sidearmside"), new(SettingsPage.Replay, "GunCameraBlade115SidearmHeight", "settings-guncamerablade115sidearmheight"), new(SettingsPage.Replay, "GunCameraBlade115SidearmTopTilt", "settings-guncamerablade115sidearmtoptilt"), new(SettingsPage.Replay, "GunCameraBlade40LongYaw", "settings-guncamerablade40longyaw"), new(SettingsPage.Replay, "GunCameraBlade40SidearmYaw", "settings-guncamerablade40sidearmyaw"), new(SettingsPage.Replay, "GunCameraBlade90LongYaw", "settings-guncamerablade90longyaw"), new(SettingsPage.Replay, "GunCameraBlade90SidearmYaw", "settings-guncamerablade90sidearmyaw"), new(SettingsPage.Replay, "GunCameraBlade115LongYaw", "settings-guncamerablade115longyaw"), new(SettingsPage.Replay, "GunCameraBlade115SidearmYaw", "settings-guncamerablade115sidearmyaw"),
        new(SettingsPage.Interface, "HideHudOnCamera", "settings-hide-hud"), new(SettingsPage.Interface, "LockPlayerInput", "settings-lock-camera"), new(SettingsPage.Interface, "ShowSwitchNotifications", "settings-notifications"),
        new(SettingsPage.Offscreen, "LiveOffscreenBackend", "offscreen-recording-backend"), new(SettingsPage.Offscreen, "OffscreenOutputDirectory", "offscreen-output-directory"), new(SettingsPage.Offscreen, "OffscreenWidth", "offscreen-output-width"), new(SettingsPage.Offscreen, "OffscreenHeight", "offscreen-output-height"), new(SettingsPage.Offscreen, "OffscreenFrameRate", "record-fps"), new(SettingsPage.Offscreen, "ObsWebSocketUrl", "record-obs-url"), new(SettingsPage.Offscreen, "ObsWebSocketPassword", "record-obs-password"), new(SettingsPage.Offscreen, "FfmpegPath", "record-ffmpeg"), new(SettingsPage.Offscreen, "OffscreenEncoder", "offscreen-encoder"), new(SettingsPage.Offscreen, "OffscreenVideoQuality", "offscreen-quality"), new(SettingsPage.Offscreen, "OffscreenVideoBitrateKbps", "offscreen-bitrate"), new(SettingsPage.Offscreen, "FfmpegVideoPreset", "settings-preset"), new(SettingsPage.Offscreen, "OffscreenCaptureDirectorAudio", "offscreen-director-audio"), new(SettingsPage.Offscreen, "OffscreenMuteOtherObsAudio", "offscreen-mute-other-audio"), new(SettingsPage.Offscreen, "OffscreenCaptureVoiceModAudio", "settings-voice-offscreen"), new(SettingsPage.Offscreen, "OffscreenAudioAtPlayer", "offscreen-audio-at-player"), new(SettingsPage.Offscreen, "OffscreenUseIndependentPlayerRenderer", "offscreen-independent-player-renderer"), new(SettingsPage.Offscreen, "OffscreenDynamicLights", "offscreen-dynamic-lights"),
        new(SettingsPage.Accessibility, "EnableModelOutlines", "settings-model-outlines"), new(SettingsPage.Accessibility, "ModelOutlineColor", "settings-outline-color"), new(SettingsPage.Accessibility, "ModelOutlineThickness", "settings-outline-thickness"), new(SettingsPage.Accessibility, "ModelOutlineThroughObstacles", "settings-outline-through-obstacles"), new(SettingsPage.Accessibility, "EnableGreenScreenSupport", "settings-green-screen-support"), new(SettingsPage.Accessibility, "EnableGreenScreenSky", "settings-green-screen-sky"), new(SettingsPage.Accessibility, "GreenScreenSkyHideClouds", "settings-green-screen-hide-clouds"), new(SettingsPage.Experimental, "ReplayUseDedicatedRenderer", "settings-dedicated-replay-renderer")
    ];
}
