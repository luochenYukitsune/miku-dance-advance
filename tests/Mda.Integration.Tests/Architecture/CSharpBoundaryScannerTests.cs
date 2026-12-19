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

    [Fact]
    public void B2_InterpolatedAliasQualifiersPreserveExpressionsWhileFormatSpecifiersStayStripped()
    {
        string source = """
            namespace Yukiori.Application;

            internal sealed class InterpolatedQualifierHost
            {
                public string FromGlobal() => $"{global::Yukiori.Application.Commands.CommandEnvelope.Id}";
                public string FromGlobalWithFormat() => $"{global::EditableSceneObject.Name:SceneLightingEditor}";
                public string FromExternAlias() => $"{ext::Yukiori.Application.MotionEditing.MotionEditor.Tag}";
                public string FromRawGlobal() => $$___
                    literal {SceneProjectSession} ignored, code {{global::Yukiori.Application.Commands.ProjectRevisionState.Current}} detected
                    ___;
                public string FromAtDollarAndNested(int count)
                    => @$"at-dollar {nameof(SceneCompositionEditor)} nested {$"inner {nameof(PmaProjectStore)}"} fmt={count:SceneTrackEditor}";
            }
            """.Replace("___", "\"\"\"", StringComparison.Ordinal);

        var scan = CSharpBoundaryScanner.Parse(source);

        Assert.Equal(
            ["CommandEnvelope", "EditableSceneObject", "MotionEditor", "PmaProjectStore", "ProjectRevisionState", "SceneCompositionEditor"],
            scan.FindForbiddenIdentifiers([
                "CommandEnvelope",
                "EditableSceneObject",
                "MotionEditor",
                "PmaProjectStore",
                "ProjectRevisionState",
                "SceneCompositionEditor",
                "SceneLightingEditor",
                "SceneProjectSession",
                "SceneTrackEditor"
            ]));

        Assert.Equal(
            ["Yukiori.Application.Commands", "Yukiori.Application.MotionEditing"],
            scan.FindForbiddenNamespaceReferences([
                "Yukiori.Application.Commands",
                "Yukiori.Application.MotionEditing"
            ]));
    }

    [Fact]
    public void B3_ExtractTopLevelTypesHandlesMultilineNestedAttributesDelegatesAndExcludesFileLocalTypes()
    {
        const string source = """
            [assembly: System.CLSCompliant(false)]
            using	@Commands . Sub;
            global
            using	static	global::Yukiori.Application . @SceneLightingEditor;

            namespace Yukiori.Application
            {
                [System.Text.Json.Serialization.JsonDerivedType(
                    typeof(string),
                    "bar")]
                public sealed class MultiLineAttributedType
                {
                    private sealed class NestedInside { }
                }

                [System.Diagnostics.CodeAnalysis.SuppressMessage(
                    "Category",
                    "Rule",
                    Justification = "nested [brackets] in string")]
                [CustomAttr(
                    new[] { 1, 2 },
                    Items = [typeof(int)])]
                public sealed record class NestedBracketRecord(int Value);

                public readonly record struct SampleRecordStruct(int X);
                public interface ISampleInterface { }
                public enum SampleEnum { A, B }
                public delegate (int A, string B)[]? SampleTupleDelegate<T>(T value) where T : notnull;
                file sealed class FileLocalOnlyHelper { }
            }
            """;

        var scan = CSharpBoundaryScanner.Parse(source);

        Assert.Contains("Commands.Sub", scan.UsingNamespaces);
        Assert.Contains("Yukiori.Application.SceneLightingEditor", scan.UsingStaticTypes);
        Assert.Equal(
            ["ISampleInterface", "MultiLineAttributedType", "NestedBracketRecord", "SampleEnum", "SampleRecordStruct", "SampleTupleDelegate"],
            scan.DeclaredTopLevelTypes.OrderBy(t => t, StringComparer.Ordinal).ToArray());
        Assert.DoesNotContain("NestedInside", scan.DeclaredTopLevelTypes);
        Assert.DoesNotContain("FileLocalOnlyHelper", scan.DeclaredTopLevelTypes);
    }

    [Fact]
    public void ExtractMethodBlock_SkipsPriorCallSitesAndMemberInvocations()
    {
        const string source = """
            internal static class Helper
            {
                internal static void Caller(int x)
                {
                    if (x > 0)
                    {
                        TargetMethod(x);
                        other.TargetMethod(x);
                        _ = typeof(EditableSceneObject);
                    }
                }

                private static void TargetMethod(int x)
                {
                    _ = x;
                }
            }
            """;

        string stripped = CSharpBoundaryScanner.StripCommentsAndStrings(source);
        string targetBlock = CSharpBoundaryScanner.ExtractMethodBlock(stripped, "TargetMethod");

        CSharpBoundaryScanner.AssertNoForbiddenIdentifiers("Helper.TargetMethod", targetBlock, ["EditableSceneObject"]);
    }

    [Fact]
    public void PartialTypeScan_ExtractsAllMemberKindsAndCrossPartialReferencesAccurately()
    {
        const string source = """
            namespace Yukiori.Application;

            public sealed class PrecedingNonPartialException(string msg) : System.Exception(msg)
            {
                public string Detail { get; } = msg;
            }

            public sealed partial class SampleSession
            {
                private sealed record NestedEntry(OtherNested? Tag = null);
                private delegate void NestedCallback(int step);
                private double fieldA, fieldB = 1.0;
                private int PropValue { get; set; }
                private event System.Action? Changed;
                partial void HookMethod();

                private void Run(SampleSession peer, int shadowedParam)
                {
                    _ = fieldA;
                    _ = this.shadowedParam;
                    _ = peer.RemoteField;
                    RemoteMethod();
                    System.Action del = RemoteDelegateTarget;
                    _ = del;
                    RemoteEvent += OnChanged;
                    _ = RemoteProp;
                    RemoteProp = 5;
                    var row = new NestedEntry(Tag: null) with { Tag = null };
                    _ = row;
                }

                private void OnChanged() { }
            }
            """;

        var scan = CSharpBoundaryScanner.Parse(source);
        var partial = Assert.Single(scan.PartialTypes);
        Assert.Equal("SampleSession", partial.TypeName);

        Assert.Contains(partial.DeclaredMembers, m => m.Name == "NestedEntry" && m.Kind == PartialMemberKind.NestedType && m.IsStatic);
        Assert.Contains(partial.DeclaredMembers, m => m.Name == "NestedCallback" && m.Kind == PartialMemberKind.NestedType && m.IsStatic);
        Assert.Contains(partial.DeclaredMembers, m => m.Name == "fieldA" && m.Kind == PartialMemberKind.Field);
        Assert.Contains(partial.DeclaredMembers, m => m.Name == "fieldB" && m.Kind == PartialMemberKind.Field);
        Assert.Contains(partial.DeclaredMembers, m => m.Name == "PropValue" && m.Kind == PartialMemberKind.Property);
        Assert.Contains(partial.DeclaredMembers, m => m.Name == "Changed" && m.Kind == PartialMemberKind.Event);
        Assert.Contains(partial.DeclaredMembers, m => m.Name == "HookMethod" && m.Kind == PartialMemberKind.Method && m.IsPartialSignatureOnly);
        Assert.Contains(partial.DeclaredMembers, m => m.Name == "Run" && m.Kind == PartialMemberKind.Method && !m.IsPartialSignatureOnly);

        Assert.Contains("RemoteMethod", partial.DirectMemberReferences);
        Assert.Contains("RemoteDelegateTarget", partial.DirectMemberReferences);
        Assert.Contains("RemoteEvent", partial.DirectMemberReferences);
        Assert.Contains("RemoteProp", partial.DirectMemberReferences);
        Assert.Contains("shadowedParam", partial.DirectMemberReferences); // explicit this.shadowedParam
        Assert.Contains("RemoteField", partial.SameTypeInstanceReferences);
        Assert.Contains("OtherNested", partial.NestedTypeStaticReferences);
        Assert.DoesNotContain("Tag", partial.DirectMemberReferences);
    }
}
