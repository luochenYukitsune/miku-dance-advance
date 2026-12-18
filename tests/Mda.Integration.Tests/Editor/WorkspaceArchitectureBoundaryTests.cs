// Copyright (c) 2026 luochen Yukitsune.
// SPDX-License-Identifier: MPL-2.0
// This Source Code Form is subject to the terms of the Mozilla Public
// License, v. 2.0. If a copy of the MPL was not distributed with this
// file, You can obtain one at https://mozilla.org/MPL/2.0/.

using System.Runtime.CompilerServices;
using Xunit;

namespace Mda.Integration.Tests;

public sealed class WorkspaceArchitectureBoundaryTests
{
    [Fact]
    public void EditorProjectWorkspacePartials_HaveZeroReferencesToEditorSceneInspectorViewModel()
    {
        string appDir = Path.Combine(FindRepositoryRoot(), "src", "Mda.App");
        var workspaceFiles = Directory.GetFiles(appDir, "EditorProjectWorkspace*.cs", SearchOption.TopDirectoryOnly);
        Assert.NotEmpty(workspaceFiles);

        var violations = new List<string>();
        foreach (string file in workspaceFiles)
        {
            string[] lines = File.ReadAllLines(file);
            for (int i = 0; i < lines.Length; i++)
            {
                if (lines[i].Contains("EditorSceneInspectorViewModel", StringComparison.Ordinal))
                    violations.Add($"{Path.GetFileName(file)}:{i + 1}: {lines[i].Trim()}");
            }
        }

        Assert.True(
            violations.Count == 0,
            "EditorProjectWorkspace*.cs must not depend on EditorSceneInspectorViewModel:" + Environment.NewLine
            + string.Join(Environment.NewLine, violations));
    }

    [Fact]
    public void E3Collaborators_ExistAndDoNotReferenceViewModelsOrEditorWindow()
    {
        string appDir = Path.Combine(FindRepositoryRoot(), "src", "Mda.App");
        string[] collaboratorFiles =
        [
            "WorkspaceMaterialReloader.cs",
            "WorkspaceSaveCoordinator.cs",
            "EditorSceneRecoveryValidator.cs",
            "SceneTrackEquality.cs"
        ];

        string[] forbiddenTokens =
        [
            "EditorSceneInspectorViewModel",
            "EditorWindow"
        ];

        var violations = new List<string>();
        foreach (string fileName in collaboratorFiles)
        {
            string fullPath = Path.Combine(appDir, fileName);
            Assert.True(File.Exists(fullPath), $"Expected E3 collaborator file '{fileName}' to exist.");
            string[] lines = File.ReadAllLines(fullPath);
            for (int i = 0; i < lines.Length; i++)
            {
                foreach (string token in forbiddenTokens)
                {
                    if (lines[i].Contains(token, StringComparison.Ordinal))
                        violations.Add($"{fileName}:{i + 1} references '{token}': {lines[i].Trim()}");
                }
            }
        }

        Assert.True(
            violations.Count == 0,
            "E3 collaborators must stay decoupled from UI ViewModels/Windows:" + Environment.NewLine
            + string.Join(Environment.NewLine, violations));
    }

    private static string FindRepositoryRoot([CallerFilePath] string sourceFile = "")
    {
        var current = new DirectoryInfo(Path.GetDirectoryName(sourceFile)!);
        while (current is not null)
        {
            if (File.Exists(Path.Combine(current.FullName, "Yukiori.slnx")))
                return current.FullName;
            current = current.Parent;
        }
        throw new InvalidOperationException("Unable to locate repository root containing Yukiori.slnx.");
    }
}
