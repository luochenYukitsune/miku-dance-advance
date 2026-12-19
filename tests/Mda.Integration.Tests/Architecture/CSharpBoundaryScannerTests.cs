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

    [Fact]
    public void B1_MultiArgGenericFieldAndEventInitializersDoNotTruncateOrPolluteDeclaredMembers()
    {
        const string source = """
            namespace Yukiori.Application;

            public sealed partial class SampleSession
            {
                private readonly System.Collections.Generic.IReadOnlyDictionary<string, int> map =
                    new System.Collections.Generic.Dictionary<string, int>(TimelineComparer);
                private readonly object nestedMap =
                    new System.Collections.Generic.Dictionary<string, TimelineNested>();
                private readonly System.Func<int, bool> fn = Create<int, bool>(TimelineMethod);
                private event System.Action? Changed = CreateHandler<string, int>(TimelineEventHook);
                private bool cmpA = LeftVal < RightVal, cmpB = RightVal > LeftVal;
            }
            """;

        var scan = CSharpBoundaryScanner.Parse(source);
        var partial = Assert.Single(scan.PartialTypes);

        Assert.Contains(partial.DeclaredMembers, m => m.Name == "map" && m.Kind == PartialMemberKind.Field);
        Assert.Contains(partial.DeclaredMembers, m => m.Name == "nestedMap" && m.Kind == PartialMemberKind.Field);
        Assert.Contains(partial.DeclaredMembers, m => m.Name == "fn" && m.Kind == PartialMemberKind.Field);
        Assert.Contains(partial.DeclaredMembers, m => m.Name == "Changed" && m.Kind == PartialMemberKind.Event);
        Assert.Contains(partial.DeclaredMembers, m => m.Name == "cmpA" && m.Kind == PartialMemberKind.Field);
        Assert.Contains(partial.DeclaredMembers, m => m.Name == "cmpB" && m.Kind == PartialMemberKind.Field);

        Assert.DoesNotContain(partial.DeclaredMembers, m => m.Name == "int");
        Assert.DoesNotContain(partial.DeclaredMembers, m => m.Name == "bool");
        Assert.DoesNotContain(partial.DeclaredMembers, m => m.Name == "TimelineNested");

        Assert.Contains("TimelineComparer", partial.DirectMemberReferences);
        Assert.Contains("TimelineNested", partial.DirectMemberReferences);
        Assert.Contains("TimelineMethod", partial.DirectMemberReferences);
        Assert.Contains("TimelineEventHook", partial.DirectMemberReferences);
        Assert.Contains("LeftVal", partial.DirectMemberReferences);
        Assert.Contains("RightVal", partial.DirectMemberReferences);
    }

    [Fact]
    public void B3_SwitchExpressionArmsAndBlockScopedShadowingDoNotSuppressPriorOrSwitchReferences()
    {
        const string source = """
            namespace Yukiori.Application;

            public sealed partial class SampleSession
            {
                private int EvalSwitch(int mode)
                {
                    var v = mode switch { 0 => 1, TimelineConst => 2, OtherConst => 3, _ => 4 };
                    System.Func<int, int> f = mode switch { 0 => lambdaParamA => lambdaParamA + 1, _ => lambdaParamB => lambdaParamB + 2 };
                    return v + f(mode);
                }

                private void SiblingBlockAndLambdaBypassAttempt()
                {
                    _ = TimelinePropBeforeBlock;
                    if (false)
                    {
                        int TimelinePropBeforeBlock = 0;
                        _ = TimelinePropBeforeBlock;
                    }
                    _ = TimelinePropBeforeLambda;
                    System.Func<int, int> g = TimelinePropBeforeLambda => TimelinePropBeforeLambda + 1;
                    _ = g;
                    _ = TimelinePropAfterBlock;
                }

                private void CleanShadowedMethod(int ShadowedParam)
                {
                    int ShadowedLocal = 1;
                    _ = ShadowedParam;
                    _ = ShadowedLocal;
                }
            }
            """;

        var scan = CSharpBoundaryScanner.Parse(source);
        var partial = Assert.Single(scan.PartialTypes);

        Assert.Contains("TimelineConst", partial.DirectMemberReferences);
        Assert.Contains("OtherConst", partial.DirectMemberReferences);
        Assert.Contains("TimelinePropBeforeBlock", partial.DirectMemberReferences);
        Assert.Contains("TimelinePropBeforeLambda", partial.DirectMemberReferences);
        Assert.Contains("TimelinePropAfterBlock", partial.DirectMemberReferences);

        Assert.DoesNotContain("lambdaParamA", partial.DirectMemberReferences);
        Assert.DoesNotContain("lambdaParamB", partial.DirectMemberReferences);
        Assert.DoesNotContain("ShadowedParam", partial.DirectMemberReferences);
        Assert.DoesNotContain("ShadowedLocal", partial.DirectMemberReferences);
    }

    [Fact]
    public void B4_NullForgivingUsingStaticUsingAliasPropertyReceiverQualifiedNewAndWithExpressionsAreDetected()
    {
        const string partialSource = """
            namespace Yukiori.Application;

            public sealed partial record SampleSession
            {
                private void CheckSameType(SampleSession? other)
                {
                    other!.TimelineViaNullForgiving();
                    _ = this!.TimelineViaThisBang;
                    _ = this with { RealtimeInitProp = true };
                    _ = other with { RealtimePeerWithProp = true };
                    _ = other! with { RealtimePeerBangWithProp = true };
                }
            }
            """;

        var partialScan = CSharpBoundaryScanner.Parse(partialSource);
        var partial = Assert.Single(partialScan.PartialTypes);
        Assert.Contains("TimelineViaNullForgiving", partial.SameTypeInstanceReferences);
        Assert.Contains("RealtimePeerWithProp", partial.SameTypeInstanceReferences);
        Assert.Contains("RealtimePeerBangWithProp", partial.SameTypeInstanceReferences);
        Assert.Contains("TimelineViaThisBang", partial.DirectMemberReferences);
        Assert.Contains("RealtimeInitProp", partial.DirectMemberReferences);

        const string externalSource = """
            using static Yukiori.Application.SampleSession;
            using S = Yukiori.Application.SampleSession;

            namespace Yukiori.Application;

            internal sealed class ExternalCaller
            {
                private SampleSession? Current { get; }
                private SampleSession? ExprProp => Current;

                internal void Run(S? aliasParam)
                {
                    TimelineStaticViaUsingStatic();
                    S.TimelineStaticViaAlias();
                    aliasParam!.TimelineViaAliasInstance();
                    Current.TimelineViaAutoProp();
                    ExprProp!.TimelineViaExprProp();
                    var q = new Yukiori.Application.SampleSession();
                    q.TimelineViaQualifiedNew();
                    _ = Current with { RealtimeViaExternalWith = true };
                    _ = Current! with { RealtimeViaExternalBangWith = true };
                }
            }
            """;

        var extScan = CSharpBoundaryScanner.Parse(externalSource);
        Assert.True(extScan.ExternalTypeMemberAccesses.TryGetValue("SampleSession", out var accessed),
            "Expected SampleSession entries in ExternalTypeMemberAccesses.");
        Assert.Contains("TimelineStaticViaUsingStatic", accessed);
        Assert.Contains("TimelineStaticViaAlias", accessed);
        Assert.Contains("TimelineViaAliasInstance", accessed);
        Assert.Contains("TimelineViaAutoProp", accessed);
        Assert.Contains("TimelineViaExprProp", accessed);
        Assert.Contains("TimelineViaQualifiedNew", accessed);
        Assert.Contains("RealtimeViaExternalWith", accessed);
        Assert.Contains("RealtimeViaExternalBangWith", accessed);
    }

    [Fact]
    public void PartialTypeScan_HandlesExpressionBodiedCtorWithInitializerExplicitInterfaceIndexerSameTypePropsAndBracelessPartialRecord()
    {
        const string source = """
            namespace Yukiori.Application;

            public sealed partial record BracelessRecord(TimelineParamType Item);

            public sealed partial class EdgeHost
            {
                private EdgeHost? PeerProp { get; }
                private EdgeHost? peerA, peerB;

                public EdgeHost() => _ = new HelperBox { Value = 1 }.Touch(TimelineAfterInitializer());

                int ICustomIndexable.this[int index]
                {
                    get => TimelineFromExplicitIndexer();
                }

                private void UsePeerProps()
                {
                    PeerProp!.TimelineViaPeerProp();
                    peerB?.TimelineViaMultiField();
                }
            }
            """;

        var scan = CSharpBoundaryScanner.Parse(source);
        Assert.Equal(2, scan.PartialTypes.Count);

        var braceless = Assert.Single(scan.PartialTypes, p => p.TypeName == "BracelessRecord");
        Assert.Contains("TimelineParamType", braceless.DirectMemberReferences);

        var host = Assert.Single(scan.PartialTypes, p => p.TypeName == "EdgeHost");
        Assert.Contains("TimelineAfterInitializer", host.DirectMemberReferences);
        Assert.Contains("TimelineFromExplicitIndexer", host.DirectMemberReferences);
        Assert.Contains("TimelineViaPeerProp", host.SameTypeInstanceReferences);
        Assert.Contains("TimelineViaMultiField", host.SameTypeInstanceReferences);
    }

    [Fact]
    public void AcpR2_Blocking1_ParenthesizedAndMultiParamLambdaParametersDoNotLeakToOuterScope()
    {
        const string source = """
            namespace Yukiori.Application;

            public sealed partial class SampleSession
            {
                private void BypassAfterParenthesizedLambdas()
                {
                    System.Action<int> a = (TimelineMethodAfterBlockLambda) => { _ = TimelineMethodAfterBlockLambda; };
                    TimelineMethodAfterBlockLambda();

                    System.Func<int, int> b = (TimelinePropAfterExprLambda) => TimelinePropAfterExprLambda + 1;
                    _ = TimelinePropAfterExprLambda;

                    System.Func<int, int, int> c = (int first, int TimelinePropAfterMultiParam) => first + TimelinePropAfterMultiParam;
                    _ = TimelinePropAfterMultiParam;

                    System.Action<SampleSession> d = (SampleSession PeerParam) => { PeerParam.TimelineViaLambdaPeer(); };
                    _ = PeerParam;

                    _ = a;
                    _ = b;
                    _ = c;
                    _ = d;
                }

                private void CleanInsideParenthesizedLambdasOnly()
                {
                    System.Action<int> blockOnly = (CleanBlockParam) => { _ = CleanBlockParam; };
                    System.Func<int, int, int> exprOnly = (int CleanMultiA, int CleanMultiB) => CleanMultiA + CleanMultiB;
                    _ = blockOnly;
                    _ = exprOnly;
                }
            }
            """;

        var scan = CSharpBoundaryScanner.Parse(source);
        var partial = Assert.Single(scan.PartialTypes);

        // References occurring AFTER parenthesized / multi-param lambdas must NOT be shadowed by leaked lambda params.
        Assert.Contains("TimelineMethodAfterBlockLambda", partial.DirectMemberReferences);
        Assert.Contains("TimelinePropAfterExprLambda", partial.DirectMemberReferences);
        Assert.Contains("TimelinePropAfterMultiParam", partial.DirectMemberReferences);
        Assert.Contains("PeerParam", partial.DirectMemberReferences);
        Assert.Contains("TimelineViaLambdaPeer", partial.SameTypeInstanceReferences);

        // Lambda parameters used ONLY inside their own lambda body must remain shadowed.
        Assert.DoesNotContain("CleanBlockParam", partial.DirectMemberReferences);
        Assert.DoesNotContain("CleanMultiA", partial.DirectMemberReferences);
        Assert.DoesNotContain("CleanMultiB", partial.DirectMemberReferences);
    }

    [Fact]
    public void AcpR2_Blocking2_SwitchExpressionParenthesizedAndTuplePatternsAreNotTreatedAsLambdas()
    {
        const string source = """
            namespace Yukiori.Application;

            public sealed partial class SampleSession
            {
                private int EvalSwitchPatterns(int mode, int left, int right)
                {
                    int a = mode switch
                    {
                        (TimelineConst) => 2,
                        not (TimelineNotConst) => 3,
                        _ => 4
                    };

                    int b = (left, right) switch
                    {
                        (TimelineConstA, TimelineConstB) => 1,
                        _ => 2
                    };

                    System.Func<int, int, int> f = mode switch
                    {
                        0 => (lambdaLeft, lambdaRight) => lambdaLeft + lambdaRight,
                        _ => (lambdaSingle) => lambdaSingle + 1
                    };

                    return a + b + f(left, right);
                }
            }
            """;

        var scan = CSharpBoundaryScanner.Parse(source);
        var partial = Assert.Single(scan.PartialTypes);

        // Parenthesized & tuple constant patterns in switch arms must be detected as direct member references.
        Assert.Contains("TimelineConst", partial.DirectMemberReferences);
        Assert.Contains("TimelineNotConst", partial.DirectMemberReferences);
        Assert.Contains("TimelineConstA", partial.DirectMemberReferences);
        Assert.Contains("TimelineConstB", partial.DirectMemberReferences);

        // Lambdas in switch arm bodies (`0 => (a, b) => a + b`) must still bind their parameters cleanly.
        Assert.DoesNotContain("lambdaLeft", partial.DirectMemberReferences);
        Assert.DoesNotContain("lambdaRight", partial.DirectMemberReferences);
        Assert.DoesNotContain("lambdaSingle", partial.DirectMemberReferences);
    }

    [Fact]
    public void AcpR2_Blocking3_AdvanceMemberEndTracksParenAndBracketDepthAcrossCtorInitializersAndNestedRecords()
    {
        const string source = """
            namespace Yukiori.Application;

            public sealed partial class SampleSession
            {
                private sealed record NestedLambdaRecord(System.Func<int, int> Fn)
                    : BaseRecord(x => x + 1)
                {
                    public int NestedProp { get; }
                }

                public SampleSession(System.Func<int, int> fn) { }
                public SampleSession(HelperBox box) { }

                public SampleSession() : this(x => x + 1)
                {
                    TimelineInsideLambdaCtor();
                }

                public void TimelineAfterLambdaCtor() { }

                public SampleSession(int seed) : this(new HelperBox { Value = seed })
                {
                    TimelineInsideInitCtor();
                }

                public int TimelinePropAfterInitCtor { get; set; }

                public SampleSession(string tag) : this(x => { int y = x + 1; return y; })
                    => TimelineInExprCtorBody();

                public void TimelineAfterExprCtor() { }
            }
            """;

        var scan = CSharpBoundaryScanner.Parse(source);
        var partial = Assert.Single(scan.PartialTypes);

        Assert.Contains(partial.DeclaredMembers, m => m.Name == "NestedLambdaRecord" && m.Kind == PartialMemberKind.NestedType);
        Assert.Contains(partial.DeclaredMembers, m => m.Name == "TimelineAfterLambdaCtor" && m.Kind == PartialMemberKind.Method);
        Assert.Contains(partial.DeclaredMembers, m => m.Name == "TimelinePropAfterInitCtor" && m.Kind == PartialMemberKind.Property);
        Assert.Contains(partial.DeclaredMembers, m => m.Name == "TimelineAfterExprCtor" && m.Kind == PartialMemberKind.Method);

        Assert.Contains("TimelineInsideLambdaCtor", partial.DirectMemberReferences);
        Assert.Contains("TimelineInsideInitCtor", partial.DirectMemberReferences);
        Assert.Contains("TimelineInExprCtorBody", partial.DirectMemberReferences);
    }

    [Fact]
    public void AcpR2_NonBlocking1To3_ChainedWithMultiDeclaratorCaseWhenPatternsAndBracelessUsingScopeDepth()
    {
        const string partialSource = """
            namespace Yukiori.Application;

            public sealed partial record SampleSession
            {
                private void CheckChainedWithAndBracelessUsing(SampleSession? other)
                {
                    _ = this with { } with { RealtimeChainedThisWith = true };
                    _ = other with { } with { RealtimeChainedPeerWith = true };
                    _ = new SampleSession { } with { RealtimeObjInitWith = true };
                    _ = new SampleSession()! with { RealtimeNewBangWith = true };

                    using (var ShadowedUsing = AcquireScope())
                        RunHelper(() => { _ = ShadowedUsing; }, ShadowedUsing);
                }

                private void AfterBracelessUsingCheck()
                {
                    using (var ScopedAndLaterReferenced = AcquireScope())
                        RunHelper(() => { _ = ScopedAndLaterReferenced; }, ScopedAndLaterReferenced);
                    _ = ScopedAndLaterReferenced;
                }
            }
            """;

        var partialScan = CSharpBoundaryScanner.Parse(partialSource);
        var partial = Assert.Single(partialScan.PartialTypes);

        Assert.Contains("RealtimeChainedThisWith", partial.DirectMemberReferences);
        Assert.Contains("RealtimeChainedPeerWith", partial.SameTypeInstanceReferences);
        Assert.Contains("RealtimeObjInitWith", partial.SameTypeInstanceReferences);
        Assert.Contains("RealtimeNewBangWith", partial.SameTypeInstanceReferences);
        Assert.DoesNotContain("ShadowedUsing", partial.DirectMemberReferences);
        Assert.Contains("ScopedAndLaterReferenced", partial.DirectMemberReferences);

        const string externalSource = """
            namespace Yukiori.Application;

            internal sealed class ExternalEdgeCaller
            {
                private SampleSession? multiA, multiB;

                internal void Run(SampleSession? paramSession, int unrelatedParam, object? raw)
                {
                    _ = multiA;
                    multiB!.TimelineViaSecondDeclarator();

                    switch (raw)
                    {
                        case SampleSession caseSession:
                            caseSession.TimelineViaCasePattern();
                            break;
                    }

                    int r = raw switch
                    {
                        SampleSession whenSession when whenSession.TimelineViaWhenPattern() => 1,
                        _ => 0
                    };

                    _ = paramSession with { } with { RealtimeExternalChainedWith = true };
                    _ = new SampleSession { } with { RealtimeExternalObjInitWith = true };
                    _ = new SampleSession()! with { RealtimeExternalNewBangWith = true };
                    _ = unrelatedParam.UnrelatedIntMember();
                    _ = r;
                }
            }
            """;

        var extScan = CSharpBoundaryScanner.Parse(externalSource);
        Assert.True(extScan.ExternalTypeMemberAccesses.TryGetValue("SampleSession", out var accessed),
            "Expected SampleSession entries in ExternalTypeMemberAccesses.");
        Assert.Contains("TimelineViaSecondDeclarator", accessed);
        Assert.Contains("TimelineViaCasePattern", accessed);
        Assert.Contains("TimelineViaWhenPattern", accessed);
        Assert.Contains("RealtimeExternalChainedWith", accessed);
        Assert.Contains("RealtimeExternalObjInitWith", accessed);
        Assert.Contains("RealtimeExternalNewBangWith", accessed);
        Assert.DoesNotContain("UnrelatedIntMember", accessed);
    }

    [Fact]
    public void AcpR3_ExprLambdaFollowedByComma_ReleasesScopeAcrossSwitchArmsAndCallArguments()
    {
        const string source = """
            namespace Yukiori.Application;

            public sealed partial class SampleSession
            {
                private System.Func<int, int> EvalExprLambdaCommaScopes(int mode, int otherVal)
                {
                    System.Func<int, int> f = mode switch
                    {
                        0 => (TimelineConstAcrossArm) => TimelineConstAcrossArm + 1,
                        (TimelineConstAcrossArm) => _ => 0,
                        1 => (TimelineBodyAcrossArm) => TimelineBodyAcrossArm + 2,
                        2 => _ => TimelineBodyAcrossArm,
                        _ => _ => 0
                    };

                    Invoke((TimelineArgAfterExprLambda) => TimelineArgAfterExprLambda + 1, TimelineArgAfterExprLambda);
                    Invoke(TimelineSingleParamAfterComma => TimelineSingleParamAfterComma + 1, TimelineSingleParamAfterComma());
                    System.Func<int, int>[] arr =
                    {
                        (TimelineElemAfterExprLambda) => TimelineElemAfterExprLambda,
                        _ => TimelineElemAfterExprLambda
                    };

                    // Comparison `<` / `>` across a comma must NOT be misclassified as a generic argument list.
                    Invoke((TimelineCompareNumArg) => TimelineCompareNumArg < otherVal, TimelineCompareNumArg > 0);
                    Invoke((TimelineCompareIdentArg) => TimelineCompareIdentArg < otherVal, TimelineCompareIdentArg > otherVal);

                    _ = arr;
                    return f;
                }
            }
            """;

        var scan = CSharpBoundaryScanner.Parse(source);
        var partial = Assert.Single(scan.PartialTypes);

        Assert.Contains("TimelineConstAcrossArm", partial.DirectMemberReferences);
        Assert.Contains("TimelineBodyAcrossArm", partial.DirectMemberReferences);
        Assert.Contains("TimelineArgAfterExprLambda", partial.DirectMemberReferences);
        Assert.Contains("TimelineSingleParamAfterComma", partial.DirectMemberReferences);
        Assert.Contains("TimelineElemAfterExprLambda", partial.DirectMemberReferences);
        Assert.Contains("TimelineCompareNumArg", partial.DirectMemberReferences);
        Assert.Contains("TimelineCompareIdentArg", partial.DirectMemberReferences);
    }

    [Fact]
    public void AcpR3_GenericArgumentCommas_DoNotPrematurelyPopExprLambdaOrResetSwitchArmBody()
    {
        const string source = """
            namespace Yukiori.Application;

            public sealed partial class SampleSession
            {
                private void CheckGenericCommasInsideExprLambdaAndSwitch(int mode)
                {
                    System.Func<int, string> g1 = cleanSingleGenericParam => Combine<int, string>(cleanSingleGenericParam);
                    System.Func<int, System.Collections.Generic.Dictionary<int, string>> g2 =
                        (cleanDictInitParam) => new System.Collections.Generic.Dictionary<int, string> { [cleanDictInitParam] = "ok" };
                    System.Func<int, string> g3 =
                        cleanNestedGenericParam => Combine<int, System.Collections.Generic.Dictionary<string, int>>(cleanNestedGenericParam);

                    System.Func<int, int, int> armWithGeneric = mode switch
                    {
                        0 => Make<int, string>() ?? (cleanSwitchArmLeft, cleanSwitchArmRight) => cleanSwitchArmLeft + cleanSwitchArmRight,
                        (TimelinePatternAfterGenericArm) => (_, _) => 0,
                        _ => (_, _) => 1
                    };

                    _ = g1;
                    _ = g2;
                    _ = g3;
                    _ = armWithGeneric;
                }
            }
            """;

        var scan = CSharpBoundaryScanner.Parse(source);
        var partial = Assert.Single(scan.PartialTypes);

        // Commas inside `<T1, T2>` must NOT prematurely pop IsExprLambda or reset InSwitchArmBody.
        Assert.DoesNotContain("cleanSingleGenericParam", partial.DirectMemberReferences);
        Assert.DoesNotContain("cleanDictInitParam", partial.DirectMemberReferences);
        Assert.DoesNotContain("cleanNestedGenericParam", partial.DirectMemberReferences);
        Assert.DoesNotContain("cleanSwitchArmLeft", partial.DirectMemberReferences);
        Assert.DoesNotContain("cleanSwitchArmRight", partial.DirectMemberReferences);

        // The real top-level comma terminating arm 0 must still reset InSwitchArmBody so arm 1's pattern is detected.
        Assert.Contains("TimelinePatternAfterGenericArm", partial.DirectMemberReferences);
    }

    [Fact]
    public void AcpR3_NB2_NB3_BracelessUsingObjectInitAndExternalPatternEdgeCases()
    {
        const string partialSource = """
            namespace Yukiori.Application;

            public sealed partial class SampleSession
            {
                private void CheckBracelessUsingWithInitializerAndSwitch(int mode)
                {
                    using (var cleanObjInitUsing = AcquireScope())
                        new HelperBox { Value = 1 }.Use(cleanObjInitUsing);

                    using (var cleanSwitchUsing = AcquireScope())
                        _ = mode switch { 0 => 1, _ => 2 } + UseInt(cleanSwitchUsing);

                    using (var TimelineAfterObjInitUsing = AcquireScope())
                        new HelperBox { Value = 1 }.Use(TimelineAfterObjInitUsing);
                    _ = TimelineAfterObjInitUsing;
                }
            }
            """;

        var partialScan = CSharpBoundaryScanner.Parse(partialSource);
        var partial = Assert.Single(partialScan.PartialTypes);

        Assert.DoesNotContain("cleanObjInitUsing", partial.DirectMemberReferences);
        Assert.DoesNotContain("cleanSwitchUsing", partial.DirectMemberReferences);
        Assert.Contains("TimelineAfterObjInitUsing", partial.DirectMemberReferences);

        const string externalSource = """
            namespace Yukiori.Application;

            internal sealed class ExternalPatternEdgeCaller
            {
                internal void Run(object? raw, (SampleSession, int, int) pair, OtherHelper SomeTupleConst)
                {
                    switch (raw)
                    {
                        case global::Yukiori.Application.SampleSession globalCaseSession:
                            globalCaseSession.TimelineViaGlobalCase();
                            break;
                    }

                    if (raw is SampleSession isAndSession and not null)
                        isAndSession.TimelineViaIsAndPattern();

                    if (raw is global::Yukiori.Application.SampleSession globalIsAndSession and not null)
                        globalIsAndSession.TimelineViaGlobalIsAndPattern();

                    int p = pair switch
                    {
                        (SampleSession tupleSession, SomeTupleConst, 3) => tupleSession.TimelineViaTuplePattern(),
                        _ => 0
                    };
                    _ = SomeTupleConst.UnrelatedTupleConstMember();
                    _ = p;
                }
            }
            """;

        var extScan = CSharpBoundaryScanner.Parse(externalSource);
        Assert.True(extScan.ExternalTypeMemberAccesses.TryGetValue("SampleSession", out var accessed),
            "Expected SampleSession entries in ExternalTypeMemberAccesses.");
        Assert.Contains("TimelineViaGlobalCase", accessed);
        Assert.Contains("TimelineViaIsAndPattern", accessed);
        Assert.Contains("TimelineViaGlobalIsAndPattern", accessed);
        Assert.Contains("TimelineViaTuplePattern", accessed);
        Assert.DoesNotContain("UnrelatedTupleConstMember", accessed);
    }

    [Fact]
    public void AcpR4_GenericArgStructuralValidation_RejectsComparisonBypassesAcrossSwitchParensIndexerShiftAndContextualKeywords()
    {
        const string source = """
            namespace Yukiori.Application;

            public sealed partial class SampleSession
            {
                private bool EvalBypassPaths(int mode, int a, int b, int[] arr, int idx, int where, int when, int and, int or)
                {
                    // Path A: switch expression arm ending with `< b,` followed by relational pattern `> (Const) => true`.
                    bool pathA = mode switch
                    {
                        0 => a < b,
                        > (TimelineConstPathA) => true,
                        _ => false
                    };

                    // Path B: parenthesized single-value expressions, call expressions, and array indexers inside comparisons across a comma.
                    Invoke((TimelineCompareParenRhs) => TimelineCompareParenRhs < (mode), TimelineCompareParenRhs > (0));
                    Invoke((TimelineCompareParenLhs) => TimelineCompareParenLhs < mode, (TimelineCompareParenLhs) > (0));
                    Invoke((TimelineCompareCallRhs) => TimelineCompareCallRhs < Helper(a, b), TimelineCompareCallRhs > (0));
                    Invoke((TimelineCompareIndexer) => TimelineCompareIndexer < arr[idx], TimelineCompareIndexer > (0));

                    // Path C: top-level right-shift `>>` and contextual keyword variable names (`where`/`when`/`and`/`or`).
                    Invoke((TimelineCompareRightShift) => TimelineCompareRightShift < mode, TimelineCompareRightShift >> 1);
                    Invoke((TimelineCompareWhereVar) => TimelineCompareWhereVar < mode, TimelineCompareWhereVar > where);
                    Invoke((TimelineCompareWhenVar) => TimelineCompareWhenVar < mode, TimelineCompareWhenVar > when);
                    Invoke((TimelineCompareAndVar) => TimelineCompareAndVar < mode, TimelineCompareAndVar > and);
                    Invoke((TimelineCompareOrVar) => TimelineCompareOrVar < mode, TimelineCompareOrVar > or);

                    return pathA;
                }
            }
            """;

        var scan = CSharpBoundaryScanner.Parse(source);
        var partial = Assert.Single(scan.PartialTypes);

        Assert.Contains("TimelineConstPathA", partial.DirectMemberReferences);
        Assert.Contains("TimelineCompareParenRhs", partial.DirectMemberReferences);
        Assert.Contains("TimelineCompareParenLhs", partial.DirectMemberReferences);
        Assert.Contains("TimelineCompareCallRhs", partial.DirectMemberReferences);
        Assert.Contains("TimelineCompareIndexer", partial.DirectMemberReferences);
        Assert.Contains("TimelineCompareRightShift", partial.DirectMemberReferences);
        Assert.Contains("TimelineCompareWhereVar", partial.DirectMemberReferences);
        Assert.Contains("TimelineCompareWhenVar", partial.DirectMemberReferences);
        Assert.Contains("TimelineCompareAndVar", partial.DirectMemberReferences);
        Assert.Contains("TimelineCompareOrVar", partial.DirectMemberReferences);
    }

    [Fact]
    public void AcpR4_GenericArgStructuralValidation_PreservesValidUnboundTupleArrayRankNestedAndPatternGenerics()
    {
        const string source = """
            namespace Yukiori.Application;

            public sealed partial class SampleSession
            {
                private void CheckValidGenericSyntax(object raw)
                {
                    System.Func<int, string> unbound =
                        cleanUnboundParam => FormatType(typeof(System.Collections.Generic.Dictionary<,>), cleanUnboundParam);
                    System.Func<int, string> tupleAndJagged =
                        cleanTupleGenParam => Combine<(int, string), int[][]>(cleanTupleGenParam);
                    System.Func<int, string> rankAndNamedTuple =
                        cleanRankGenParam => Combine<int[,], (string Key, int Value)>(cleanRankGenParam);
                    System.Func<int, string> nested =
                        cleanNestedGenParam => Combine<int, System.Collections.Generic.Dictionary<string, int>>(cleanNestedGenParam);
                    System.Func<object, bool> patternAnd =
                        cleanPatternGenParam => cleanPatternGenParam is System.Collections.Generic.Dictionary<int, string> and not null && Check(cleanPatternGenParam);

                    _ = raw;
                    _ = unbound;
                    _ = tupleAndJagged;
                    _ = rankAndNamedTuple;
                    _ = nested;
                    _ = patternAnd;
                }
            }
            """;

        var scan = CSharpBoundaryScanner.Parse(source);
        var partial = Assert.Single(scan.PartialTypes);

        Assert.DoesNotContain("cleanUnboundParam", partial.DirectMemberReferences);
        Assert.DoesNotContain("cleanTupleGenParam", partial.DirectMemberReferences);
        Assert.DoesNotContain("cleanRankGenParam", partial.DirectMemberReferences);
        Assert.DoesNotContain("cleanNestedGenParam", partial.DirectMemberReferences);
        Assert.DoesNotContain("cleanPatternGenParam", partial.DirectMemberReferences);
    }

    [Fact]
    public void AcpR4_NB1_ExternalTypeMemberAccesses_CapturesCaseSwitchArmAndParenthesizedAndPatterns()
    {
        const string externalSource = """
            namespace Yukiori.Application;

            internal sealed class ExternalAndPatternCaller
            {
                internal int Run(object? raw, OtherHelper unrelated)
                {
                    switch (raw)
                    {
                        case SampleSession caseAndSession and not null:
                            caseAndSession.TimelineViaCaseAndPattern();
                            break;
                        case global::Yukiori.Application.SampleSession globalCaseAndSession and not null:
                            globalCaseAndSession.TimelineViaGlobalCaseAndPattern();
                            break;
                    }

                    int armResult = raw switch
                    {
                        SampleSession armAndSession and not null => armAndSession.TimelineViaSwitchArmAndPattern(),
                        _ => 0
                    };

                    if (raw is (SampleSession parenAndSession and not null))
                        parenAndSession.TimelineViaParenIsAndPattern();

                    _ = unrelated.UnrelatedAndPatternMember();
                    return armResult;
                }
            }
            """;

        var extScan = CSharpBoundaryScanner.Parse(externalSource);
        Assert.True(extScan.ExternalTypeMemberAccesses.TryGetValue("SampleSession", out var accessed),
            "Expected SampleSession entries in ExternalTypeMemberAccesses.");
        Assert.Contains("TimelineViaCaseAndPattern", accessed);
        Assert.Contains("TimelineViaGlobalCaseAndPattern", accessed);
        Assert.Contains("TimelineViaSwitchArmAndPattern", accessed);
        Assert.Contains("TimelineViaParenIsAndPattern", accessed);
        Assert.DoesNotContain("UnrelatedAndPatternMember", accessed);
    }

    [Fact]
    public void AcpR5_TypeItemStateMachine_RejectsMultiplicationNullConditionalPredefinedDotDanglingQualifiersAndNotPattern()
    {
        const string source = """
            namespace Yukiori.Application;

            public sealed partial class SampleSession
            {
                private bool EvalAcpR5BypassPaths(int mode, int a, int b, Holder? holder)
                {
                    // Blocking #1: multiplication, null-conditional, and predefined-type member access inside comparisons across a comma.
                    Invoke((TimelineMulRhs) => TimelineMulRhs < a * b, TimelineMulRhs > (0));
                    Invoke((TimelineMulLhs) => TimelineMulLhs < a, TimelineMulLhs * b > (0));
                    Invoke((TimelineNullCond) => TimelineNullCond < holder?.Value, TimelineNullCond > (0));
                    Invoke((TimelinePredefinedMember) => TimelinePredefinedMember < int.MaxValue, TimelinePredefinedMember > (0));

                    // Closed state-machine boundary rejections: suffix + `.`, dangling `.` / `::`, pointer before `<`, extra tuple identifier.
                    Invoke((TimelineSpaceNullDot) => TimelineSpaceNullDot < holder? .Value, TimelineSpaceNullDot > (0));
                    Invoke((TimelineDanglingDot) => TimelineDanglingDot < a., TimelineDanglingDot > (0));
                    Invoke((TimelineDanglingAlias) => TimelineDanglingAlias < global::, TimelineDanglingAlias > (0));
                    Invoke((TimelineArraySuffixDot) => TimelineArraySuffixDot < a[].Length, TimelineArraySuffixDot > (0));
                    Invoke((TimelinePtrGeneric) => TimelinePtrGeneric < a*<int>, TimelinePtrGeneric > (0));
                    Invoke((TimelineTupleExtraIdent) => TimelineTupleExtraIdent < (int First Extra, int Second), TimelineTupleExtraIdent > (0));

                    // NB-1: negated relational switch arm pattern after `< b,`.
                    bool negRel = mode switch
                    {
                        0 => a < b,
                        not > (TimelineConstNegRel) => true,
                        _ => false
                    };

                    return negRel;
                }
            }
            """;

        var scan = CSharpBoundaryScanner.Parse(source);
        var partial = Assert.Single(scan.PartialTypes);

        Assert.Contains("TimelineMulRhs", partial.DirectMemberReferences);
        Assert.Contains("TimelineMulLhs", partial.DirectMemberReferences);
        Assert.Contains("TimelineNullCond", partial.DirectMemberReferences);
        Assert.Contains("TimelinePredefinedMember", partial.DirectMemberReferences);
        Assert.Contains("TimelineSpaceNullDot", partial.DirectMemberReferences);
        Assert.Contains("TimelineDanglingDot", partial.DirectMemberReferences);
        Assert.Contains("TimelineDanglingAlias", partial.DirectMemberReferences);
        Assert.Contains("TimelineArraySuffixDot", partial.DirectMemberReferences);
        Assert.Contains("TimelinePtrGeneric", partial.DirectMemberReferences);
        Assert.Contains("TimelineTupleExtraIdent", partial.DirectMemberReferences);
        Assert.Contains("TimelineConstNegRel", partial.DirectMemberReferences);
    }

    [Fact]
    public void AcpR5_TypeItemStateMachine_PreservesNestedGenericQualifiedGlobalNullableArrayAndNamedPointerTuples()
    {
        const string source = """
            namespace Yukiori.Application;

            public sealed partial class SampleSession
            {
                private unsafe void CheckValidAcpR5GenericSyntax()
                {
                    System.Func<int, string> nestedQualified =
                        cleanNestedQualified => Combine<Outer<int>.Inner<string>, int>(cleanNestedQualified);
                    System.Func<int, string> globalArrayNullable =
                        cleanGlobalArrayNullable => Combine<global::System.Collections.Generic.Dictionary<string, int?>[]?, int>(cleanGlobalArrayNullable);
                    System.Func<int, string> pointerNamedTuple =
                        cleanPointerNamedTuple => Combine<(int* Ptr, int? Opt, int[] Arr), int>(cleanPointerNamedTuple);
                    System.Func<int, string> unboundArity =
                        cleanUnboundArity => FormatType(typeof(System.Func<,,>), cleanUnboundArity);
                    System.Func<int, string> complexSuffix =
                        cleanComplexSuffix => Combine<byte**, int?[]?>(cleanComplexSuffix);

                    _ = nestedQualified;
                    _ = globalArrayNullable;
                    _ = pointerNamedTuple;
                    _ = unboundArity;
                    _ = complexSuffix;
                }
            }
            """;

        var scan = CSharpBoundaryScanner.Parse(source);
        var partial = Assert.Single(scan.PartialTypes);

        Assert.DoesNotContain("cleanNestedQualified", partial.DirectMemberReferences);
        Assert.DoesNotContain("cleanGlobalArrayNullable", partial.DirectMemberReferences);
        Assert.DoesNotContain("cleanPointerNamedTuple", partial.DirectMemberReferences);
        Assert.DoesNotContain("cleanUnboundArity", partial.DirectMemberReferences);
        Assert.DoesNotContain("cleanComplexSuffix", partial.DirectMemberReferences);
    }
}
