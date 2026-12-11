# copyfix

[한국어](README.ko.md)

A Windows tool that **checks a folder copy, tells you why things are missing, and repairs it**.

## Why

After copying a development folder to another disk, `robocopy /L` reported 418,671 missing files. Most of them were the same files counted again and again by **following links (junctions)**. The real state was:

| Actual state | Count |
|---|---|
| Empty folder where a link should be | 4,796 |
| Missing files | 13,670 |
| Missing folders | 1,210 |
| Missing links | 84 |

copyfix compared 680,000 files in 4.6 seconds and broke the result down like this. After the repair, `robocopy /L` reported no differences either.

## Download

Get it from [Releases](../../releases). Each program is a single file with .NET included; nothing to install.

- `copyfix-gui.exe` — window
- `copyfix.exe` — command line

The files are not code-signed, so Windows may show a "Windows protected your PC" warning the first time.

The language follows the Windows display language (Korean on Korean Windows, English otherwise). Change it with the button in the window, or `--lang en` / `--lang ko` on the command line.

## Usage

### Window

1. Choose the source folder and the destination (the copy). You can drag folders in.
2. Press **Check**. Nothing is changed; you see the differences and their causes.
3. Press **Repair**. It first shows what will be done, then repairs and compares everything again.

**Parallel tasks** is how many folders and files are handled at once (`--threads` on the command line). If a USB disk or a network drive stalls or slows down, try 1 or 2.

### When progress stops

After 15 seconds without any progress, the status line (one line on the command line) says so. copyfix then asks the source and destination drives whether they respond, and words the warning accordingly.

- **A drive does not respond** (red) — a problem with the storage device, its cable or power, or its driver. The drive and the item it is stuck on are shown.
- **The drives respond** (yellow) — a slow device may be working through queued writes, or another program such as antivirus may be holding a file.

It only warns; the task is not aborted. When the device responds again the warning goes away and the work continues, and anything that failed meanwhile stays "Unresolved" in the final verification. Closing the window during a stall asks whether to end right away instead of waiting (a `*.~copyfix` temporary file left behind is cleaned up by the next repair).

### Command line

```
copyfix D:\dev E:\backup\dev                              check only
copyfix D:\dev E:\backup\dev --fix                        repair, then check again
copyfix D:\dev E:\backup\dev --exclude node_modules       leave something out
```

| Option | Meaning |
|---|---|
| `--fix` | Repair the differences. Without it, only check. |
| `--content` | Also compare the full content of files whose size and modified time match (slow, most certain). |
| `--exclude <pattern>` | A name or path to leave out. Repeatable; `*` and `?` are allowed. A bare name (`node_modules`) matches at any depth; a pattern with `\` (`build\cache`) is a path from the top of the folder. A full path inside the source or destination folder (`E:\backup\dev\old`) also works, and a pattern that cannot apply, such as a path outside both folders, is pointed out. |
| `--relink` | When a real copy sits where a link should be, remove the copy and create the link, but only if everything in it also exists, identical, where the link will point. |
| `--overwrite-newer` | Also overwrite files that are newer in the destination. |
| `--no-verify` | Skip the content check after each copied file. |
| `--threads <N>` | Number of parallel tasks (default: follows the CPU cores; up to 16 for scanning, 8 for copying). Lower it to 1 or 2 if an external disk stalls or slows down. |
| `--report <file>` / `--no-report` | Path of the detailed report (CSV) / write no report. |
| `--lang <ko\|en>` | Language of the messages. |

Exit code: `0` everything in the source is in the destination, exactly; `1` differences remain; `2` error.

The last two columns of the report, `status` and `type`, are fixed codes for scripts (for example `Fixed`, `MissingFile`). They do not change with the language.

## What it repairs, and what it leaves alone

**Repaired**

- Missing folders and files, including paths over 260 characters, reserved names such as `nul`, names ending in a space or a dot, and names that differ only by case (WSL folders).
- Files with a different size (or different content, with `--content`).
- Links (junctions, symbolic links, WSL links) are recreated as links, not followed. A link that pointed inside the source points to the same place inside the copy.
- An empty folder standing where a link should be is replaced by the link.

**Reported only**

- Items that exist only in the destination (never deleted).
- Files that are newer in the destination.
- A folder or file with content standing where a link should be (with `--relink`, replaced only when identical).
- Items of a different kind, such as a file versus a folder.

**Safeguards**

- The default is check only.
- A file is copied under a temporary name, read back from the disk and compared with the source, and only then put in place. An interrupted run leaves no half-written file.
- Nothing is written through a link in the destination.
- The source folder is only read.

## Causes it reports

It is a link / the path is too long / reserved Windows name / the name ends in a space or a dot / names differing only by case / created after the copy (estimate) / in use by another program (with its name and PID) / no permission / disk full, and so on.

## Limits

- Verified on NTFS-to-NTFS copies. exFAT external disks and network shares are not well tested yet.
- Permissions (ACLs) and the modified time of folders that already exist are not compared.

## Build and test

Needs the .NET 9 SDK.

```
.\build.ps1                small exes that need the .NET runtime (out\)
.\build.ps1 -Standalone    single exes with the runtime included (out-standalone\)
dotnet test tests\CopyFix.Tests.csproj
```

The tests build source and destination trees in a temporary folder, run the real `copyfix.exe`, and check the result on disk. Set `COPYFIX_EXE` to test another executable (for example the single-file build) with the same tests.

## License

[MIT](LICENSE)
