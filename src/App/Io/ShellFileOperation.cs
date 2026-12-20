using System;
using System.Runtime.ExceptionServices;
using System.Runtime.InteropServices;
using System.Threading;

namespace VideoSplitJoiner.App.Io;

/// <summary>What the shell said it would do when it was about to delete a file (T-292).</summary>
internal enum ShellDeleteAnswer
{
    /// <summary>It never got as far as saying: the file could not be opened for the delete.</summary>
    NotAsked,

    /// <summary>It would put the file into the Recycle Bin.</summary>
    WouldRecycle,

    /// <summary>It would delete the file for good, so the delete was refused.</summary>
    WouldDestroy,

    /// <summary>It put the file into the Recycle Bin, and handed back the item there (T-293).</summary>
    Recycled,
}

/// <summary>
/// One delete through <c>IFileOperation</c> that goes ahead only when the shell says it will recycle (T-292).
///
/// <para><c>SHFileOperation</c> gives the caller no say: asked silently to delete a file it cannot recycle (one on
/// a network share, for one), it destroys it and returns success. <c>IFileOperation</c> calls
/// <c>PreDeleteItem</c> first, with <c>TSF_DELETE_RECYCLE_IF_POSSIBLE</c> set when it means to recycle, and a
/// failure returned from there cancels the delete.</para>
///
/// <para><b>That flag is not the whole answer:</b> it is set for a file too big for the bin too, which the shell
/// then destroys. <see cref="RecycleBinLimits"/> covers that, before this is ever called.</para>
///
/// <para>Runs on a thread of its own: <c>IFileOperation</c> works only in a single-threaded apartment, and a batch
/// hands its backups over from the thread pool.</para>
/// </summary>
internal static class ShellFileOperation
{
    private static readonly Guid FileOperationClass = new("3ad05575-8857-4850-9277-11b85bdb8e09");

    /// <summary>
    /// Delete <paramref name="fullPath"/> if the shell will recycle it. With <paramref name="askOnly"/> the delete is
    /// refused either way, so nothing is touched and only the answer comes back.
    /// </summary>
    /// <param name="recycledAs">Told, after a recycle, where in the bin the file now is, or null when the shell does
    /// not say (T-297).</param>
    public static ShellDeleteAnswer Delete(
        string fullPath, uint operationFlags, bool askOnly, Action<string?>? recycledAs = null)
    {
        var answer = ShellDeleteAnswer.NotAsked;
        string? inBin = null;
        Exception? failure = null;

        var thread = new Thread(() =>
        {
            try
            {
                answer = DeleteOnThisThread(fullPath, operationFlags, askOnly, out inBin);
            }
            catch (Exception ex)
            {
                failure = ex;   // an exception escaping a thread would end the process
            }
        })
        {
            IsBackground = true,
        };

        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
        thread.Join();

        if (failure is not null)
        {
            ExceptionDispatchInfo.Capture(failure).Throw();
        }

        if (answer == ShellDeleteAnswer.Recycled)
        {
            recycledAs?.Invoke(inBin);
        }

        return answer;
    }

    private static ShellDeleteAnswer DeleteOnThisThread(
        string fullPath, uint operationFlags, bool askOnly, out string? inBin)
    {
        var type = Type.GetTypeFromCLSID(FileOperationClass, throwOnError: true)!;
        var operation = (IFileOperation)Activator.CreateInstance(type)!;
        IShellItem? item = null;
        try
        {
            Marshal.ThrowExceptionForHR(operation.SetOperationFlags(operationFlags));

            var iid = typeof(IShellItem).GUID;
            Marshal.ThrowExceptionForHR(SHCreateItemFromParsingName(fullPath, IntPtr.Zero, ref iid, out item));

            var gate = new RecycleOnlyGate(askOnly);
            Marshal.ThrowExceptionForHR(operation.DeleteItem(item!, gate));

            // Fails whenever the gate refused. What matters is what the gate saw, and the caller checks the file.
            operation.PerformOperations();
            inBin = gate.InBin;
            return gate.Answer;
        }
        finally
        {
            if (item is not null)
            {
                Marshal.ReleaseComObject(item);
            }

            Marshal.ReleaseComObject(operation);
        }
    }

    [DllImport("shell32.dll", CharSet = CharSet.Unicode)]
    private static extern int SHCreateItemFromParsingName(
        string path, IntPtr bindContext, ref Guid iid, [MarshalAs(UnmanagedType.Interface)] out IShellItem? item);

    /// <summary>Lets a delete through only when the shell says the file will be recycled.</summary>
    internal sealed class RecycleOnlyGate : IFileOperationProgressSink
    {
        private const uint TSF_DELETE_RECYCLE_IF_POSSIBLE = 0x80;
        private const int E_ABORT = unchecked((int)0x80004004);

        private readonly bool _askOnly;

        public RecycleOnlyGate(bool askOnly) => _askOnly = askOnly;

        public ShellDeleteAnswer Answer { get; private set; }

        /// <summary>The path of the item the shell made in the bin, when it gives one.</summary>
        public string? InBin { get; private set; }

        public int PreDeleteItem(uint flags, IShellItem item)
        {
            var recycles = (flags & TSF_DELETE_RECYCLE_IF_POSSIBLE) != 0;
            Answer = recycles ? ShellDeleteAnswer.WouldRecycle : ShellDeleteAnswer.WouldDestroy;
            return recycles && !_askOnly ? 0 : E_ABORT;
        }

        public int StartOperations() => 0;

        public int FinishOperations(int result) => 0;

        public int PreRenameItem(uint flags, IShellItem item, string? name) => 0;

        public int PostRenameItem(uint flags, IShellItem item, string? name, int result, IShellItem? created) => 0;

        public int PreMoveItem(uint flags, IShellItem item, IShellItem destination, string? name) => 0;

        public int PostMoveItem(uint flags, IShellItem item, IShellItem destination, string? name, int result, IShellItem? created) => 0;

        public int PreCopyItem(uint flags, IShellItem item, IShellItem destination, string? name) => 0;

        public int PostCopyItem(uint flags, IShellItem item, IShellItem destination, string? name, int result, IShellItem? created) => 0;

        /// <summary>
        /// The proof that the file is in the bin: the delete succeeded and the shell names the item it made there.
        /// It gives no item for a file it destroyed.
        /// </summary>
        public int PostDeleteItem(uint flags, IShellItem item, int result, IShellItem? created)
        {
            if (result >= 0 && created is not null)
            {
                Answer = ShellDeleteAnswer.Recycled;
                InBin = PathOf(created);
            }

            return 0;
        }

        public int PreNewItem(uint flags, IShellItem destination, string? name) => 0;

        public int PostNewItem(uint flags, IShellItem destination, string? name, string? template, uint attributes, int result, IShellItem? created) => 0;

        public int UpdateProgress(uint total, uint soFar) => 0;

        public int ResetTimer() => 0;

        public int PauseTimer() => 0;

        public int ResumeTimer() => 0;

        private static string? PathOf(IShellItem item)
        {
            const uint SIGDN_FILESYSPATH = 0x80058000;
            if (item is not IShellItemNames names || names.GetDisplayName(SIGDN_FILESYSPATH, out var text) != 0)
            {
                return null;
            }

            try
            {
                return Marshal.PtrToStringUni(text);
            }
            finally
            {
                Marshal.FreeCoTaskMem(text);
            }
        }
    }

    /// <summary><c>IShellItem</c> again, as far as its name: the same object, asked through its first three methods.</summary>
    [ComImport, Guid("43826d1e-e718-42ee-bc55-a1e261c37bfe"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IShellItemNames
    {
        [PreserveSig] int BindToHandler(IntPtr bindContext, ref Guid handler, ref Guid iid, out IntPtr result);

        [PreserveSig] int GetParent(out IntPtr parent);

        [PreserveSig] int GetDisplayName(uint form, out IntPtr name);
    }

    // The two interfaces below are COM vtables: every method, in this order, whether or not it is called.

    [ComImport, Guid("43826d1e-e718-42ee-bc55-a1e261c37bfe"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    internal interface IShellItem
    {
    }

    [ComImport, Guid("04b0f1a7-9490-44bc-96e1-4296a31252e2"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    internal interface IFileOperationProgressSink
    {
        [PreserveSig] int StartOperations();

        [PreserveSig] int FinishOperations(int result);

        [PreserveSig] int PreRenameItem(uint flags, IShellItem item, [MarshalAs(UnmanagedType.LPWStr)] string? name);

        [PreserveSig] int PostRenameItem(uint flags, IShellItem item, [MarshalAs(UnmanagedType.LPWStr)] string? name, int result, IShellItem? created);

        [PreserveSig] int PreMoveItem(uint flags, IShellItem item, IShellItem destination, [MarshalAs(UnmanagedType.LPWStr)] string? name);

        [PreserveSig] int PostMoveItem(uint flags, IShellItem item, IShellItem destination, [MarshalAs(UnmanagedType.LPWStr)] string? name, int result, IShellItem? created);

        [PreserveSig] int PreCopyItem(uint flags, IShellItem item, IShellItem destination, [MarshalAs(UnmanagedType.LPWStr)] string? name);

        [PreserveSig] int PostCopyItem(uint flags, IShellItem item, IShellItem destination, [MarshalAs(UnmanagedType.LPWStr)] string? name, int result, IShellItem? created);

        [PreserveSig] int PreDeleteItem(uint flags, IShellItem item);

        [PreserveSig] int PostDeleteItem(uint flags, IShellItem item, int result, IShellItem? created);

        [PreserveSig] int PreNewItem(uint flags, IShellItem destination, [MarshalAs(UnmanagedType.LPWStr)] string? name);

        [PreserveSig] int PostNewItem(uint flags, IShellItem destination, [MarshalAs(UnmanagedType.LPWStr)] string? name, [MarshalAs(UnmanagedType.LPWStr)] string? template, uint attributes, int result, IShellItem? created);

        [PreserveSig] int UpdateProgress(uint total, uint soFar);

        [PreserveSig] int ResetTimer();

        [PreserveSig] int PauseTimer();

        [PreserveSig] int ResumeTimer();
    }

    [ComImport, Guid("947aab5f-0a5c-4c13-b4d6-4bf7836fc9f8"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IFileOperation
    {
        [PreserveSig] int Advise(IFileOperationProgressSink sink, out uint cookie);

        [PreserveSig] int Unadvise(uint cookie);

        [PreserveSig] int SetOperationFlags(uint flags);

        [PreserveSig] int SetProgressMessage([MarshalAs(UnmanagedType.LPWStr)] string message);

        [PreserveSig] int SetProgressDialog(IntPtr dialog);

        [PreserveSig] int SetProperties(IntPtr properties);

        [PreserveSig] int SetOwnerWindow(IntPtr window);

        [PreserveSig] int ApplyPropertiesToItem(IShellItem item);

        [PreserveSig] int ApplyPropertiesToItems(IntPtr items);

        [PreserveSig] int RenameItem(IShellItem item, [MarshalAs(UnmanagedType.LPWStr)] string name, IFileOperationProgressSink sink);

        [PreserveSig] int RenameItems(IntPtr items, [MarshalAs(UnmanagedType.LPWStr)] string name);

        [PreserveSig] int MoveItem(IShellItem item, IShellItem destination, [MarshalAs(UnmanagedType.LPWStr)] string name, IFileOperationProgressSink sink);

        [PreserveSig] int MoveItems(IntPtr items, IShellItem destination);

        [PreserveSig] int CopyItem(IShellItem item, IShellItem destination, [MarshalAs(UnmanagedType.LPWStr)] string name, IFileOperationProgressSink sink);

        [PreserveSig] int CopyItems(IntPtr items, IShellItem destination);

        [PreserveSig] int DeleteItem(IShellItem item, IFileOperationProgressSink sink);

        [PreserveSig] int DeleteItems(IntPtr items);

        [PreserveSig] int NewItem(IShellItem destination, uint attributes, [MarshalAs(UnmanagedType.LPWStr)] string name, [MarshalAs(UnmanagedType.LPWStr)] string template, IFileOperationProgressSink sink);

        [PreserveSig] int PerformOperations();

        [PreserveSig] int GetAnyOperationsAborted([MarshalAs(UnmanagedType.Bool)] out bool aborted);
    }
}
