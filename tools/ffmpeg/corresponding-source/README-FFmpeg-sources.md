# FFmpeg source and build materials / FFmpeg 源码与构建材料

These materials accompany the pinned FFmpeg/ffprobe build (FFmpeg n9.0.2-57-gd838f9f9ae-20261114, first introduced in MDA 0.1.29 and shared by MDA releases pinning `tools/ffmpeg/manifest.json`).
这些材料对应固定版本内置 FFmpeg 与 ffprobe（n9.0.2-57-gd838f9f9ae-20261114，自 MDA 0.1.29 起引入，并适用于所有锁定同一 `tools/ffmpeg/manifest.json` 的 MDA 发行版）。

Binary: FFmpeg-Builds autobuild-2026-11-14-12-37, win64-gpl-9.0.
FFmpeg commit: d838f9f9aeb0e09b4d068e2af20a46a12640696f.
Build recipes: c9fe5114060e507409f7ee07edfd82efaf25d767.
License: GPL-3.0-or-later; each dependency retains its own included license.

Download both dependency-sources ZIP files and the build-materials ZIP.
Extract them into the same directory. They are independent ZIP archives;
no binary concatenation is needed. The source archives retain upstream
licenses, source history/submodules and patches, without modification.
All helper scripts in this archive use Unix LF line endings, and
`restore-cache-links.py` is compatible with Python 3.8+.
Run `python3 restore-cache-links.py` in Linux to recreate cache aliases.
The script also checks every source archive's SHA256 before linking.

请下载两份 dependency-sources ZIP 和 build-materials ZIP，解压到同一目录。
它们是独立压缩包，不需要拼接。依赖源码保留原始许可证、历史／子模块及补丁。
本归档内全部辅助脚本均采用 Unix LF 换行，`restore-cache-links.py` 兼容 Python 3.8+。
在 Linux 下执行 `python3 restore-cache-links.py`，校验源码哈希并恢复缓存链接。

The build-recipes directory is the complete upstream build repository at
the recorded commit. Its scripts.d files contain dependency versions,
patches and configure/build/install commands; Dockerfiles contain the
toolchain/environment definitions. See its README.md for Docker setup.
The binary-job.log contains the actual FFmpeg configure command and build
record. version.txt/buildconf.txt/license.txt record the shipped executable.
The FFmpeg source archive is the exact commit reported by this binary.

构建流程见 build-recipes/README.md。scripts.d/ 保存依赖版本、补丁和构建安装命令；
Dockerfile 保存工具链与环境定义。binary-job.log 是该二进制的实际构建记录。
FFmpeg 本体源码位于 ffmpeg-source.tar.gz，对应上述精确提交。

Use the provided build-from-source.sh instead of the upstream build.sh
for the final FFmpeg step. It uses the included source archive, avoiding
the upstream recipe's moving release/9.0 branch. Dependency build recipes
and options are unchanged. Docker and standard system toolchains are
prerequisites. These materials are corresponding source/build inputs,
not a claim of a locally repeated bit-for-bit rebuild.

最后编译 FFmpeg 时使用 build-from-source.sh，读取随附源码，避免上游脚本
直接使用会继续更新的 release/9.0 分支。依赖构建脚本和选项不变。
需要 Docker 和标准系统工具链；未宣称本地重复构建得到逐字节相同的二进制。
