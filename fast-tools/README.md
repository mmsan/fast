# fast-tools

Independent .NET Framework 4.8 console utility. The FastGoTo host does not launch it.

Run `fast-tools.exe recycle-clean` to review Recycle Bin items older than 60 days. The tool permanently deletes the selected items only after you type `DELETE`. Windows may also ask for confirmation.

`fast-tools.exe recycle-clean --yes` skips the tool's confirmation for the FastJS daily job. Windows may still show its own confirmation dialog.

When there are items to delete, the tool writes only their names and timestamps to `fast-tools-logs/yyyy-MM-dd.log` next to the executable. It keeps today and the preceding two days; older dated logs are removed when the next deletion log is opened. A logged Shell delete request does not prove Windows completed the deletion if Windows displays its own confirmation.
