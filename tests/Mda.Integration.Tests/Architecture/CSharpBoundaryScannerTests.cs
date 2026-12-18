// Copyright (c) 2026 luochen Yukitsune.
// SPDX-License-Identifier: MPL-2.0
// This Source Code Form is subject to the terms of the Mozilla Public
// License, v. 2.0. If a copy of the MPL was not distributed with this
// file, You can obtain one at https://mozilla.org/MPL/2.0/.

using Xunit;

namespace Mda.Integration.Tests.Architecture;

public sealed class CSharpBoundaryScannerTests
{
    [Fact]
    public void NegativeCases_CommentsStringsCharsRawStringsAndPreprocessorDirectivesProduceZeroFalsePositives()
    {
        const string source = """"
            // EditableSceneObject in single-line comment
            /* SceneCompositionEditor and
               Yukiori.Application.Commands.CommandEnvelope in multi-line comment */
            #region MotionEditor helper notes
            #pragma warning disable CS0168 // SceneProjectSession
            namespace Yukiori.Application;

            internal sealed class CleanRuntimeType
            {
                private const string Regular = "EditableSceneObject \"SceneCompositionEditor\"";
                private const string Verbatim = @"SceneProjectSession ""MotionEditor""";
                private const string Raw = """
                    EditableSceneObject SceneProjectSession Yukiori.Application.Commands.CommandEnvelope
                    """;
                private const char Quote = '"';
                private const char Slash = '/';
                public string Format(int count)
                    => $"EditableSceneObject literal {{SceneCompositionEditor}} count={count:D4} "
                     + $@"verbatim MotionEditor ""quoted"" value={count}";
                public int BenignMemberAccess(dynamic host) => host.Commands.Count;
            }
            #endregion
            """";

        var scan = CSharpBoundaryScanner.Parse(source);

        Assert.Empty(scan.FindForbiddenIdentifiers([
            "EditableSceneObject",
            "SceneCompositionEditor",
            "SceneProjectSession",
            "MotionEditor",
            "CommandEnvelope"
        ]));
        Assert.Empty(scan.FindForbiddenNamespaceReferences([
            "Yukiori.Application.Commands",
            "Yukiori.Application.MotionEditing"
        ]));
        Assert.Equal(["CleanRuntimeType"], scan.DeclaredTopLevelTypes);
    }

    [Fact]
    public void PositiveCases_InterpolatedExpressionsRawInterpolatedAndVerbatimIdentifiersAreDetected()
    {
        string source = """
            namespace Yukiori.Application;

            internal sealed class LeakyRuntimeType
            {
                public string FromInterpolated() => $"type={nameof(EditableSceneObject)}";
                public string FromVerbatimInterpolated() => $@"type={typeof(SceneCompositionEditor).Name}";
                public string FromRawInterpolated() => $$___
                    literal {SceneProjectSession} ignored, code {{nameof(MotionEditor)}} detected
                    ___;
                public void FromVerbatimIdentifier()
                {
                    var x = nameof(@PmaProjectStore);
                    _ = x;
                }
            }
            """.Replace("___", "\"\"\"", StringComparison.Ordinal);

        var scan = CSharpBoundaryScanner.Parse(source);

        Assert.Equal(
            ["EditableSceneObject", "MotionEditor", "PmaProjectStore", "SceneCompositionEditor"],
            scan.FindForbiddenIdentifiers([
                "EditableSceneObject",
                "SceneCompositionEditor",
                "SceneProjectSession",
                "MotionEditor",
                "PmaProjectStore"
            ]));
    }

    [Fact]
    public void PositiveCases_UsingNamespacesStaticAliasesAndQualifiedNamesAreParsedAccurately()
    {
        const string source = """
            global using Yukiori.Application.MotionEditing;
            using static global::Yukiori.Application.SceneLightingEditor;
            using CmdEnv = Yukiori.Application.Commands.CommandEnvelope;
            using RelCmd = Commands.ProjectRevisionState;

            namespace Yukiori.Application
            {
                [System.Serializable]
                public sealed class OuterHost
                {
                    private sealed class NestedEntry { }
                    public void Run()
                    {
                        using var scope = System.IO.Stream.Null;
                        _ = typeof(Yukiori.Application.SceneProjectSession);
                        _ = typeof(MotionEditing.SceneTrackEditor);
                    }
                }
            }
            """;

        var scan = CSharpBoundaryScanner.Parse(source);

        Assert.Contains("Yukiori.Application.MotionEditing", scan.UsingNamespaces);
        Assert.Contains("Yukiori.Application.SceneLightingEditor", scan.UsingStaticTypes);
        Assert.Equal("Yukiori.Application.Commands.CommandEnvelope", scan.UsingAliases["CmdEnv"]);
        Assert.Equal("Commands.ProjectRevisionState", scan.UsingAliases["RelCmd"]);
        Assert.DoesNotContain("var", scan.UsingAliases.Keys);

        Assert.Equal(
            ["Yukiori.Application.Commands", "Yukiori.Application.MotionEditing"],
            scan.FindForbiddenNamespaceReferences([
                "Yukiori.Application.Commands",
                "Yukiori.Application.MotionEditing"
            ]));

        Assert.Equal(
            ["CommandEnvelope", "ProjectRevisionState", "SceneLightingEditor", "SceneProjectSession", "SceneTrackEditor"],
            scan.FindForbiddenIdentifiers([
                "CommandEnvelope",
                "ProjectRevisionState",
                "SceneLightingEditor",
                "SceneProjectSession",
                "SceneTrackEditor"
            ]));

        // Only top-level types are reported; nested types like NestedEntry are excluded.
        Assert.Equal(["OuterHost"], scan.DeclaredTopLevelTypes);
    }

    [Fact]
    public void ExtractMethodBlock_CapturesNestedBracesAccurately()
    {
        const string source = """
            internal static class Helper
            {
                internal static void CleanMethod(int x)
                {
                    if (x > 0) { _ = x; }
                }
                internal static void LeakyMethod()
                {
                    _ = typeof(EditableSceneObject);
                }
            }
            """;

        string stripped = CSharpBoundaryScanner.StripCommentsAndStrings(source);
        string cleanBlock = CSharpBoundaryScanner.ExtractMethodBlock(stripped, "CleanMethod");
        string leakyBlock = CSharpBoundaryScanner.ExtractMethodBlock(stripped, "LeakyMethod");

        Assert.Empty(CSharpBoundaryScanner.Parse(cleanBlock).FindForbiddenIdentifiers(["EditableSceneObject"]));
        Assert.Equal(["EditableSceneObject"], CSharpBoundaryScanner.Parse(leakyBlock).FindForbiddenIdentifiers(["EditableSceneObject"]));
    }
}
