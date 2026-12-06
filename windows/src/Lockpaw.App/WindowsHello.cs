using System.Runtime.InteropServices;
using Windows.Foundation;
using Windows.Security.Credentials.UI;
using WinRT;

namespace Lockpaw;

internal enum HelloResult
{
    Verified,
    Canceled,
    Unavailable,
    Failed,
}

/// Windows Hello through UserConsentVerifier. The prompt is tied to the cover window.
/// Any failure leaves the password field as the way in.
internal static class WindowsHello
{
    private static readonly Guid InteropIid = new("39E050C3-4E74-441A-8DC0-B81104DF3A5A");

    [UnmanagedFunctionPointer(CallingConvention.StdCall)]
    private delegate int RequestForWindow(IntPtr thisPtr, IntPtr hwnd, IntPtr message, ref Guid riid, out IntPtr operation);

    public static async Task<HelloResult> RequestAsync(IntPtr hwnd)
    {
        try
        {
            var availability = await ToTask(UserConsentVerifier.CheckAvailabilityAsync());
            if (availability != UserConsentVerifierAvailability.Available)
                return HelloResult.Unavailable;

            UserConsentVerificationResult result;
            try
            {
                result = await RequestForWindowAsync(hwnd, "Unlock Lockpaw");
            }
            catch (Exception ex)
            {
                AppLog.Write("Windows Hello window request failed, trying the desktop call: " + ex.Message);
                result = await ToTask(UserConsentVerifier.RequestVerificationAsync("Unlock Lockpaw"));
            }

            return result switch
            {
                UserConsentVerificationResult.Verified => HelloResult.Verified,
                UserConsentVerificationResult.Canceled => HelloResult.Canceled,
                UserConsentVerificationResult.DeviceNotPresent or UserConsentVerificationResult.NotConfiguredForUser or UserConsentVerificationResult.DisabledByPolicy => HelloResult.Unavailable,
                _ => HelloResult.Failed,
            };
        }
        catch (Exception ex)
        {
            AppLog.Write("Windows Hello: " + ex);
            return HelloResult.Unavailable;
        }
    }

    private static async Task<UserConsentVerificationResult> RequestForWindowAsync(IntPtr hwnd, string message)
    {
        var hr = NativeMethods.WindowsCreateString(
            "Windows.Security.Credentials.UI.UserConsentVerifier",
            "Windows.Security.Credentials.UI.UserConsentVerifier".Length,
            out var className);
        if (hr < 0) Marshal.ThrowExceptionForHR(hr);

        var iid = InteropIid;
        hr = NativeMethods.RoGetActivationFactory(className, ref iid, out var factory);
        NativeMethods.WindowsDeleteString(className);
        if (hr < 0) Marshal.ThrowExceptionForHR(hr);

        try
        {
            var vtable = Marshal.ReadIntPtr(factory);
            var method = Marshal.GetDelegateForFunctionPointer<RequestForWindow>(Marshal.ReadIntPtr(vtable, 6 * IntPtr.Size));
            hr = NativeMethods.WindowsCreateString(message, message.Length, out var text);
            if (hr < 0) Marshal.ThrowExceptionForHR(hr);
            try
            {
                var operationId = typeof(IAsyncOperation<UserConsentVerificationResult>).GUID;
                hr = method(factory, hwnd, text, ref operationId, out var operationPtr);
                if (hr < 0) Marshal.ThrowExceptionForHR(hr);
                var operation = MarshalInterface<IAsyncOperation<UserConsentVerificationResult>>.FromAbi(operationPtr);
                return await ToTask(operation);
            }
            finally
            {
                NativeMethods.WindowsDeleteString(text);
            }
        }
        finally
        {
            Marshal.Release(factory);
        }
    }

    private static Task<T> ToTask<T>(IAsyncOperation<T> operation)
    {
        var source = new TaskCompletionSource<T>(TaskCreationOptions.RunContinuationsAsynchronously);
        operation.Completed = (op, status) =>
        {
            switch (status)
            {
                case AsyncStatus.Completed:
                    try { source.TrySetResult(op.GetResults()); }
                    catch (Exception ex) { source.TrySetException(ex); }
                    break;
                case AsyncStatus.Error:
                    source.TrySetException(op.ErrorCode);
                    break;
                default:
                    source.TrySetCanceled();
                    break;
            }
        };
        return source.Task;
    }
}

internal static class AccountPassword
{
    private const int LogonNetwork = 3;
    private const int ProviderDefault = 0;

    /// One check against the signed-in Windows account. An empty password is refused here
    /// so it never reaches LogonUser.
    public static bool Check(string password)
    {
        if (string.IsNullOrEmpty(password)) return false;
        var domain = Environment.UserDomainName;
        if (string.Equals(domain, Environment.MachineName, StringComparison.OrdinalIgnoreCase))
            domain = ".";
        if (!NativeMethods.LogonUser(Environment.UserName, domain, password, LogonNetwork, ProviderDefault, out var token))
            return false;
        NativeMethods.CloseHandle(token);
        return true;
    }
}
