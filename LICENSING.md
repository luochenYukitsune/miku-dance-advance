# Licensing

Copyright (c) 2026 luochen Yukitsune.

Starting from this relicense commit onward, MDA's and Yukiori's original code and documentation authored by the maintainer (to which the maintainer holds full rights to relicense) are licensed under the standard **Mozilla Public License Version 2.0** (`MPL-2.0`). The complete official license text is in [LICENSE](LICENSE).

- **Secondary License compatibility (no Exhibit B)**: this repository uses standard `MPL-2.0` and does **not** attach the Exhibit B ("Incompatible With Secondary Licenses") notice. Covered Software remains compatible with Secondary Licenses under MPL-2.0 Section 3.3. (The Exhibit B template remains in [LICENSE](LICENSE) solely as part of the unmodified official Mozilla license text.)
- **Historical releases (non-retroactive)**: versions and commits published prior to this relicense commit remain licensed under `AGPL-3.0-only` and are not retroactively revoked or altered.

Third-party material retains its own copyright notices and license terms. The top-level `MPL-2.0` license does not replace or relicense them. In particular:

- `third_party/`: each component's included license and provenance apply. Saba and the retained nanoem PMM document component use MIT (with upstream `LICENSE.md` and `LICENSE.MPL` retained unaltered for boundary completeness); Bullet uses zlib (with credited third-party notices and the selected GIMPACT zlib/libpng license); SMAA and FSR1 retain their included permissive notices. Vendor API notices are not a license for proprietary reconstruction algorithms or SDK binaries.
- `compatibility/d3d9-mme-host/upstream/`: the retained MikuDanceStudio source foundation is MIT-licensed. Upstream-derived patches retain the upstream notice. It is a third-party behavioral reconstruction, not original MMD/MMEffect source.
- `native/Mmd.Modern.Bullet.SoftBody/upstream/` and `native/Mmd.Modern.Mikktspace/upstream/`: retain the included Bullet and MikkTSpace notices. Generated altered source copies are identified by the build scripts and their manifests.
- `src/**/LICENSE*`, `src/**/GIMPACT-LICENSE-*.TXT`, source headers and inline attribution identify ports or adaptations, including Saba, nanoem, babylon-mmd, BEPUphysics (Apache-2.0), MikuDanceStudio, Avalonia, SukiUI and Phosphor. Retain these notices when copying or redistributing those portions. MDA's original additions are covered by `MPL-2.0` subject to the retained third-party terms.
- `src/Mda.App/Assets/Fonts/`: the unmodified HarmonyOS Sans fonts use the included **HarmonyOS Sans Fonts License Agreement**, not MPL-2.0, MIT or OFL. They are bundled as part of MDA software, with the full license and provenance. Do not extract and distribute them as a standalone font product.
- Original MMD/MMEffect binaries, original toon textures, user models, motions, projects and effect assets are not granted a license by this repository and are not part of its public source snapshot. Assets supplied by users remain subject to their own authors' terms.

See [THIRD_PARTY_NOTICES.md](THIRD_PARTY_NOTICES.md) for component versions, source locations, adaptations and further notices. NuGet dependencies are pinned in the project files and lock files; their own package licenses continue to apply.

External GPL tools (such as FFmpeg, `GPL-3.0-or-later`) and optional proprietary SDK/runtime components (such as Microsoft Visual C++ runtime, Microsoft DXSDK D3DX, and vendor upscaling runtimes) retain their own original terms and are excluded from the project `MPL-2.0` license. Optional proprietary SDK/runtime components must be obtained separately under their applicable terms. Publishing source interfaces does not claim that every combination with such components may be redistributed under `MPL-2.0`. No proprietary SDK binary, FFmpeg executable or original MMD runtime is included in the public source snapshot. A future binary release must satisfy the obligations of the actual components it contains; a copyright notice alone does not substitute for corresponding source where required.
