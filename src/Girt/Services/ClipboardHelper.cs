using System.Runtime.InteropServices;
using System.Threading;
using System.Windows;

namespace Girt.Services
{
    public static class ClipboardHelper
    {
        // Clipboard.SetText is really two steps: put the data on the clipboard, then flush it
        // so it survives Girt closing. The flush has to open the clipboard again. A clipboard
        // manager (Clipt) wakes up on step one and opens the clipboard to read the new text,
        // so the flush loses that race basically every time with CLIPBRD_E_CANT_OPEN, even
        // though the text is already there. Retrying SetText just sets it again, wakes Clipt
        // again and loses again, so the old retry loop failed all 10 tries every copy.
        // So the two steps are split up and only the flush gets retried. Once the data is set
        // the copy has worked, a flush that never gets in just means the text won't outlive Girt.
        public static bool TrySetText(string text)
        {
            const int maxAttempts = 10;

            var isSet = false;
            for (int attempt = 1; attempt <= maxAttempts && !isSet; attempt++)
            {
                try
                {
                    Clipboard.SetDataObject(new DataObject(DataFormats.UnicodeText, text), copy: false);
                    isSet = true;
                }
                catch (COMException)
                {
                    // Catch every attempt, including the last - an uncaught one ends up in
                    // WPF's global handler as a crash dialog
                    if (attempt < maxAttempts) Thread.Sleep(50);
                }
            }

            if (!isSet) return false;

            for (int attempt = 1; attempt <= maxAttempts; attempt++)
            {
                try
                {
                    Clipboard.Flush();
                    break;
                }
                catch (COMException)
                {
                    if (attempt < maxAttempts) Thread.Sleep(50);
                }
            }

            return true;
        }
    }
}
