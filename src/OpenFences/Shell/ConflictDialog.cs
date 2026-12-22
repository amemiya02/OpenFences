using OpenFences.App;
using OpenFences.Core;
using OpenFences.Interop;

namespace OpenFences.Shell;

/// <summary>
/// Prompts the user when a desktop file or folder dropped into a fence shares a name with an
/// existing stored item: Replace (sends old item to Recycle Bin), Keep both ("name (2)"), or Skip.
/// Uses the native Windows TaskDialogIndirect (Common Controls v6) with a MessageBoxW fallback.
/// </summary>
internal static unsafe class ConflictDialog
{
    private const int IdReplace = 101, IdKeepBoth = 102;

    public static ConflictChoice Show(NameConflict conflict)
    {
        string fileName = Path.GetFileName(conflict.IncomingPath);
        string main = !string.IsNullOrEmpty(conflict.ExistingFenceTitle)
            ? L.T("\"{0}\" already exists in \"{1}\".", fileName, conflict.ExistingFenceTitle)
            : L.T("\"{0}\" already exists in a fence.", fileName);
        string content = L.T("New item (Desktop): {0}\nExisting item ({1}): {2}",
            Describe(conflict.IncomingPath), conflict.ExistingFenceTitle ?? L.T("Fence"), Describe(conflict.ExistingPath));
        string replaceText = L.T("Replace the existing item\nSend the existing item to the Recycle Bin and keep the new one.");
        string keepText = L.T("Keep both items\nAdd the new item as \"{0}\".", conflict.UniqueKeepBothName);
        string? verify = conflict.RemainingConflicts > 1
            ? L.T("Do this for all {0} conflicts", conflict.RemainingConflicts)
            : null;

        fixed (char* pTitle = "OpenFences")
        fixed (char* pMain = main)
        fixed (char* pContent = content)
        fixed (char* pReplace = replaceText)
        fixed (char* pKeep = keepText)
        fixed (char* pVerify = verify)
        {
            TASKDIALOG_BUTTON* buttons = stackalloc TASKDIALOG_BUTTON[2];
            buttons[0] = new TASKDIALOG_BUTTON { nButtonID = IdReplace, pszButtonText = pReplace };
            buttons[1] = new TASKDIALOG_BUTTON { nButtonID = IdKeepBoth, pszButtonText = pKeep };

            var cfg = new TASKDIALOGCONFIG
            {
                cbSize = (uint)sizeof(TASKDIALOGCONFIG),
                hwndParent = 0, // top-level dialog: never trapped behind windows or parented to a desktop child
                dwFlags = Native.TDF_USE_COMMAND_LINKS | Native.TDF_ALLOW_DIALOG_CANCELLATION | Native.TDF_SIZE_TO_CONTENT,
                dwCommonButtons = Native.TDCBF_CANCEL_BUTTON,
                pszWindowTitle = pTitle,
                pszMainIcon = Native.TD_WARNING_ICON,
                pszMainInstruction = pMain,
                pszContent = pContent,
                cButtons = 2,
                pButtons = buttons,
                nDefaultButton = IdReplace,
                pszVerificationText = pVerify,
            };

            int hr = Native.TaskDialogIndirect(&cfg, out int button, out _, out int verifyChecked);
            if (hr >= 0)
            {
                var action = button switch
                {
                    IdReplace => ConflictAction.Replace,
                    IdKeepBoth => ConflictAction.KeepBoth,
                    _ => ConflictAction.Skip,
                };
                return new ConflictChoice(action, verifyChecked != 0);
            }
        }

        // Fallback if TaskDialogIndirect fails for any reason.
        int r = Native.MessageBoxW(0,
            $"{main}\n\n{content}\n\n" +
            L.T("Yes — replace the existing item (the old one goes to the Recycle Bin)\nNo — keep both (add as \"{0}\")\nCancel — leave the item on the desktop",
                conflict.UniqueKeepBothName),
            "OpenFences",
            Native.MB_YESNOCANCEL | Native.MB_ICONWARNING | Native.MB_SETFOREGROUND);

        return r switch
        {
            Native.IDYES => new ConflictChoice(ConflictAction.Replace, false),
            Native.IDNO => new ConflictChoice(ConflictAction.KeepBoth, false),
            _ => new ConflictChoice(ConflictAction.Skip, false),
        };
    }

    private static string Describe(string path)
    {
        try
        {
            if (Directory.Exists(path))
            {
                var di = new DirectoryInfo(path);
                return L.T("Folder, modified {0:g}", di.LastWriteTime);
            }
            if (File.Exists(path))
            {
                var fi = new FileInfo(path);
                return L.T("{0}, modified {1:g}", FormatSize(fi.Length), fi.LastWriteTime);
            }
        }
        catch (IOException) { }
        catch (UnauthorizedAccessException) { }
        return L.T("Unavailable");
    }

    private static string FormatSize(long bytes) => bytes switch
    {
        < 1024 => $"{bytes} B",
        < 1024 * 1024 => $"{bytes / 1024.0:0.#} KB",
        < 1024L * 1024 * 1024 => $"{bytes / (1024.0 * 1024):0.#} MB",
        _ => $"{bytes / (1024.0 * 1024 * 1024):0.##} GB",
    };
}
