// Copyright (c) 2026 luochen Yukitsune.
// SPDX-License-Identifier: MPL-2.0
// This Source Code Form is subject to the terms of the Mozilla Public
// License, v. 2.0. If a copy of the MPL was not distributed with this
// file, You can obtain one at https://mozilla.org/MPL/2.0/.

using System.Reflection;
using System.Text;
using System.Text.RegularExpressions;
using Yukiori.Application;
using Xunit;

namespace Mda.Integration.Tests;

public sealed class YukioriThreeEBoundaryTests
{
    private static readonly string[] ForbiddenEditorAndProjectTypes =
    [
        "EditableSceneObject",
        "SceneCompositionEditor",
        "SceneProjectSession",
        "SceneLightingEditor",
        "MotionEditor",
        "SceneTrackEditor",
        "PmmTrackEditor",
        "PmaProjectStore",
        "PmcProjectStore",
        "SceneProjectStore",
        "SceneAnimationProjectStore"
    ];

    private static readonly string[] TimelineFiles =
    [
        "SceneAnimationSession.SceneTracks.cs",
        "VmdSceneTracks.cs",
        "SceneMediaClock.cs",
        "PmmProjectPlayback.cs",
        "PmmProjectPlayback.CoupledSoftBodies.cs",
        "PmmProjectPlayback.DrawOrder.cs",
        "PmmProjectPlayback.SharedPhysics.cs",
        "PmmProjectPlayback.SoftBodies.cs",
        "PmmSceneTracks.cs",
        "PmmPhysicsControlTracks.cs",
        "PmmPhysicsSettings.cs",
        "PmmGravityNoise.cs",
        "PmmMotionAdapter.cs",
        "PmmAccessoryPlayback.cs",
        "PmmAccessorySampleInputs.cs",
        "PmmAccessoryScene.cs",
        "PmmAccessorySourceSnapshot.cs",
        "PmmDrawOrderPolicy.cs",
        "PmmDrawPlan.cs",
        "PmmOriginalSelfShadowAdapter.cs",
        "OfflineFrameFailureContext.cs",
        "OfflineFramePlan.cs",
        "OfflineFrameRunner.cs",
        "SceneAnimationSession.PmmControls.cs"
    ];

    private static readonly string[] RealtimeFiles =
    [
        "RealtimeRosterSession.cs",
        "RealtimeRosterActor.cs",
        "SharedReplaySession.cs",
        "SceneAnimationSession.Realtime.cs",
        "SceneAnimationSession.Roster.cs",
        "SceneAnimationSession.ActorClocks.cs"
    ];

    private static readonly string[] RealtimeIdentifiers =
    [
        "RealtimeRosterSession",
        "RealtimeRosterActor",
        "SharedReplaySession",
        "JoinGuest",
        "LeaveGuest",
        "EnableSharedActorClocks",
        "SetActorClock",
        "SetActorLoop",
        "ClearActorClock"
    ];

    private static readonly string[] TimelineIdentifiers =
    [
        "BindSceneMotion",
        "VmdSceneTracks",
        "SceneMediaClock",
        "PmmProjectPlayback",
        "PmmSceneTracks",
        "PmmPhysicsControlTracks",
        "PmmPhysicsSettings",
        "PmmGravityNoise",
        "PmmMotionAdapter",
        "PmmAccessoryPlayback",
        "PmmAccessorySampleInputs",
        "PmmAccessoryScene",
        "PmmAccessorySourceSnapshot",
        "PmmDrawOrderPolicy",
        "PmmDrawPlan",
        "PmmOriginalSelfShadowAdapter",
        "OfflineFrameFailureContext",
        "OfflineFramePlan",
        "OfflineFrameRunner"
    ];

    [Fact]
    public void RealtimeRosterCoreHasNoEditorTypeReferences()
    {
        string appDir = ApplicationSourceDir();
        string[] coreFiles =
        [
            "RealtimeRosterSession.cs",
            "SharedReplaySession.cs",
            "RuntimeSceneObject.cs",
            "RealtimeRosterActor.cs",
            "SceneAnimationSession.Roster.cs"
        ];

        foreach (string file in coreFiles)
        {
            string code = StripCommentsAndStrings(File.ReadAllText(Path.Combine(appDir, file)));
            AssertNoForbiddenIdentifiers(file, code, ForbiddenEditorAndProjectTypes);
        }

        // ValidatedSceneLayout.CreateRuntime and ValidateRuntimeComposition must stay free of editor types.
        string layoutPath = Path.Combine(appDir, "ValidatedSceneLayout.cs");
        string layoutCode = StripCommentsAndStrings(File.ReadAllText(layoutPath));
        string createRuntimeBlock = ExtractMethodBlock(layoutCode, "CreateRuntime");
        string validateCompositionBlock = ExtractMethodBlock(layoutCode, "ValidateRuntimeComposition");
        AssertNoForbiddenIdentifiers("ValidatedSceneLayout.CreateRuntime", createRuntimeBlock, ForbiddenEditorAndProjectTypes);
        AssertNoForbiddenIdentifiers("ValidatedSceneLayout.ValidateRuntimeComposition", validateCompositionBlock, ForbiddenEditorAndProjectTypes);
    }

    [Fact]
    public void TimelineAndRealtimeDriversDoNotReferenceEachOther()
    {
        string appDir = ApplicationSourceDir();

        foreach (string file in TimelineFiles)
        {
            string code = StripCommentsAndStrings(File.ReadAllText(Path.Combine(appDir, file)));
            AssertNoForbiddenIdentifiers($"Timeline/{file}", code, RealtimeIdentifiers);
        }

        foreach (string file in RealtimeFiles)
        {
            string code = StripCommentsAndStrings(File.ReadAllText(Path.Combine(appDir, file)));
            AssertNoForbiddenIdentifiers($"Realtime/{file}", code, TimelineIdentifiers);
        }
    }

    [Fact]
    public void RuntimeShadingPolicyDoesNotReferenceSceneLightingEditor()
    {
        string path = Path.Combine(ApplicationSourceDir(), "SceneModelShadingPolicy.cs");
        string code = StripCommentsAndStrings(File.ReadAllText(path));
        AssertNoForbiddenIdentifiers("SceneModelShadingPolicy.cs", code, ["SceneLightingEditor"]);
    }

    [Fact]
    public void RealtimeActorPublicSurfaceExposesNoEditorTypes()
    {
        Type[] forbidden = [typeof(EditableSceneObject), typeof(SceneCompositionEditor), typeof(SceneLightingEditor), typeof(SceneProjectSession)];
        var actorType = typeof(RealtimeRosterActor);

        foreach (var ctor in actorType.GetConstructors(BindingFlags.Public | BindingFlags.Instance))
            foreach (var p in ctor.GetParameters())
                Assert.DoesNotContain(p.ParameterType, forbidden);

        foreach (var prop in actorType.GetProperties(BindingFlags.Public | BindingFlags.Instance | BindingFlags.Static))
            Assert.DoesNotContain(prop.PropertyType, forbidden);

        foreach (var method in actorType.GetMethods(BindingFlags.Public | BindingFlags.Instance | BindingFlags.Static))
        {
            Assert.DoesNotContain(method.ReturnType, forbidden);
            foreach (var p in method.GetParameters())
                Assert.DoesNotContain(p.ParameterType, forbidden);
        }

        // RealtimeRosterSession and SharedReplaySession must expose direct neutral entry points accepting RealtimeRosterActor.
        var sessionType = typeof(RealtimeRosterSession);
        Assert.Contains(sessionType.GetConstructors(BindingFlags.Public | BindingFlags.Instance),
            c => c.GetParameters() is [var first, ..] && first.ParameterType == typeof(RealtimeRosterActor));
        Assert.Contains(sessionType.GetMethods(BindingFlags.Public | BindingFlags.Instance),
            m => m.Name == nameof(RealtimeRosterSession.Join)
                && m.GetParameters() is [_, var second, ..]
                && second.ParameterType == typeof(RealtimeRosterActor));

        var replayType = typeof(SharedReplaySession);
        Assert.Contains(replayType.GetConstructors(BindingFlags.Public | BindingFlags.Instance),
            c => c.GetParameters() is [var first, var second, ..]
                && first.ParameterType == typeof(RealtimeRosterActor)
                && second.ParameterType == typeof(RealtimeRosterActor));
        Assert.Contains(replayType.GetConstructors(BindingFlags.Public | BindingFlags.Instance),
            c => c.GetParameters() is [var first, ..]
                && first.ParameterType == typeof(IEnumerable<RealtimeRosterActor>));
    }

    [Fact]
    public void SharedReplayCoreHasZeroEditableSceneObjectOccurrences()
    {
        string path = Path.Combine(ApplicationSourceDir(), "SharedReplaySession.cs");
        string raw = File.ReadAllText(path);
        Assert.DoesNotContain("EditableSceneObject", raw, StringComparison.Ordinal);
        string stripped = StripCommentsAndStrings(raw);
        AssertNoForbiddenIdentifiers("SharedReplaySession.cs", stripped, ForbiddenEditorAndProjectTypes);
    }

    [Fact]
    public void C08_SceneAnimationSessionHasNoUndoRedoHistoryState()
    {
        string appDir = ApplicationSourceDir();
        string[] forbiddenHistoryIdentifiers =
        [
            "outsideUndo",
            "outsideRedo",
            "CanUndoOutsideParent",
            "CanRedoOutsideParent",
            "UndoOutsideParent",
            "RedoOutsideParent",
            "SceneOutsideParentHistory"
        ];

        string[] runtimeSessionFiles = Directory
            .GetFiles(appDir, "SceneAnimationSession*.cs", SearchOption.TopDirectoryOnly)
            .Select(Path.GetFileName)
            .Where(name => name is not null)
            .Select(name => name!)
            .Append("SceneOutsideParentBinding.cs")
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .OrderBy(name => name, StringComparer.OrdinalIgnoreCase)
            .ToArray();
        Assert.NotEmpty(runtimeSessionFiles);

        foreach (string file in runtimeSessionFiles)
        {
            string stripped = StripCommentsAndStrings(File.ReadAllText(Path.Combine(appDir, file)));
            AssertNoForbiddenIdentifiers(file, stripped, forbiddenHistoryIdentifiers);
        }

        // Duplicate SamePreservedWorld helper must stay unified on SceneAnimationSession.SameWorldTransform.
        string projectOutsidePath = Path.Combine(appDir, "SceneProjectSession.OutsideParents.cs");
        string projectOutsideStripped = StripCommentsAndStrings(File.ReadAllText(projectOutsidePath));
        AssertNoForbiddenIdentifiers("SceneProjectSession.OutsideParents.cs", projectOutsideStripped, ["SamePreservedWorld"]);
        Assert.Matches(@"\bSameWorldTransform\b", projectOutsideStripped);

        // Standalone editing collaborator must exist outside SceneAnimationSession.
        string historyPath = Path.Combine(appDir, "SceneOutsideParentHistory.cs");
        Assert.True(File.Exists(historyPath), "Expected standalone src/Yukiori.Application/SceneOutsideParentHistory.cs.");
        string historyStripped = StripCommentsAndStrings(File.ReadAllText(historyPath));
        Assert.Matches(@"\bclass\s+SceneOutsideParentHistory\b", historyStripped);

        // Reflection guard: SceneAnimationSession carries no Undo/Redo members or history stacks.
        const BindingFlags AllMembers = BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance | BindingFlags.Static;
        var undoRedoToken = new Regex(@"(?:^|[a-z0-9_])(?:Undo|Redo)(?:$|[A-Z0-9_])|^(?:undo|redo)(?:$|[A-Z0-9_])", RegexOptions.CultureInvariant);
        var sessionType = typeof(SceneAnimationSession);

        foreach (var field in sessionType.GetFields(AllMembers))
        {
            Assert.False(undoRedoToken.IsMatch(field.Name), $"C08 violation: unexpected Undo/Redo field '{field.Name}' on SceneAnimationSession.");
            Assert.NotEqual(typeof(SceneOutsideParentHistory), field.FieldType);
            Assert.NotEqual(typeof(Stack<SceneOutsideParentBinding[]>), field.FieldType);
        }

        foreach (var property in sessionType.GetProperties(AllMembers))
        {
            Assert.False(undoRedoToken.IsMatch(property.Name), $"C08 violation: unexpected Undo/Redo property '{property.Name}' on SceneAnimationSession.");
            Assert.NotEqual(typeof(SceneOutsideParentHistory), property.PropertyType);
            Assert.NotEqual(typeof(Stack<SceneOutsideParentBinding[]>), property.PropertyType);
        }

        foreach (var method in sessionType.GetMethods(AllMembers))
            Assert.False(undoRedoToken.IsMatch(method.Name), $"C08 violation: unexpected Undo/Redo method '{method.Name}' on SceneAnimationSession.");

        // Pure runtime internal hooks used by SceneOutsideParentHistory remain non-public and editor-free.
        var generation = sessionType.GetProperty("ModelBindingGeneration", BindingFlags.NonPublic | BindingFlags.Instance);
        Assert.NotNull(generation);
        Assert.Equal(typeof(int), generation!.PropertyType);
        Assert.Null(sessionType.GetProperty("ModelBindingGeneration", BindingFlags.Public | BindingFlags.Instance));

        var replace = sessionType.GetMethod("ReplaceOutsideParents", BindingFlags.NonPublic | BindingFlags.Instance);
        Assert.NotNull(replace);
        Assert.Null(sessionType.GetMethod("ReplaceOutsideParents", BindingFlags.Public | BindingFlags.Instance));

        var historyType = typeof(SceneOutsideParentHistory);
        Assert.NotNull(historyType.GetProperty(nameof(SceneOutsideParentHistory.CanUndo), BindingFlags.Public | BindingFlags.Instance));
        Assert.NotNull(historyType.GetProperty(nameof(SceneOutsideParentHistory.CanRedo), BindingFlags.Public | BindingFlags.Instance));
        Assert.NotNull(historyType.GetMethod(nameof(SceneOutsideParentHistory.SetOutsideParent), BindingFlags.Public | BindingFlags.Instance));
        Assert.NotNull(historyType.GetMethod(nameof(SceneOutsideParentHistory.RemoveOutsideParent), BindingFlags.Public | BindingFlags.Instance));
        Assert.NotNull(historyType.GetMethod(nameof(SceneOutsideParentHistory.Undo), BindingFlags.Public | BindingFlags.Instance));
        Assert.NotNull(historyType.GetMethod(nameof(SceneOutsideParentHistory.Redo), BindingFlags.Public | BindingFlags.Instance));
    }

    private static string ApplicationSourceDir()
        => Path.Combine(StageCAcceptanceAndDecouplingTests.FindRepoRoot(), "src", "Yukiori.Application");

    private static void AssertNoForbiddenIdentifiers(string scope, string strippedCode, IEnumerable<string> forbidden)
    {
        foreach (string id in forbidden)
        {
            if (Regex.IsMatch(strippedCode, $@"\b{Regex.Escape(id)}\b"))
                Assert.Fail($"3E boundary violation in {scope}: forbidden reference to '{id}'.");
        }
    }

    private static string ExtractMethodBlock(string code, string methodName)
    {
        int nameIndex = code.IndexOf(methodName + "(", StringComparison.Ordinal);
        Assert.True(nameIndex >= 0, $"Method '{methodName}' not found.");
        int braceStart = code.IndexOf('{', nameIndex);
        Assert.True(braceStart >= 0, $"Opening brace for '{methodName}' not found.");
        int depth = 0;
        for (int i = braceStart; i < code.Length; i++)
        {
            if (code[i] == '{') depth++;
            else if (code[i] == '}')
            {
                depth--;
                if (depth == 0) return code[nameIndex..(i + 1)];
            }
        }
        throw new InvalidOperationException($"Unbalanced braces in '{methodName}'.");
    }

    private static string StripCommentsAndStrings(string source)
    {
        var output = new StringBuilder(source.Length);
        int i = 0;
        while (i < source.Length)
        {
            char c = source[i];
            if (c == '/' && i + 1 < source.Length && source[i + 1] == '/')
            {
                i += 2;
                while (i < source.Length && source[i] != '\n') i++;
                output.Append('\n');
                continue;
            }
            if (c == '/' && i + 1 < source.Length && source[i + 1] == '*')
            {
                i += 2;
                while (i + 1 < source.Length && !(source[i] == '*' && source[i + 1] == '/')) i++;
                i += 2;
                output.Append(' ');
                continue;
            }
            if (c == '@' && i + 1 < source.Length && source[i + 1] == '"')
            {
                i += 2;
                while (i < source.Length)
                {
                    if (source[i] == '"')
                    {
                        if (i + 1 < source.Length && source[i + 1] == '"') { i += 2; continue; }
                        i++;
                        break;
                    }
                    i++;
                }
                output.Append(' ');
                continue;
            }
            if (c == '"' || c == '\'')
            {
                char quote = c;
                i++;
                while (i < source.Length && source[i] != quote)
                {
                    if (source[i] == '\\' && i + 1 < source.Length) i += 2;
                    else i++;
                }
                if (i < source.Length) i++;
                output.Append(' ');
                continue;
            }
            output.Append(c);
            i++;
        }
        return output.ToString();
    }
}
