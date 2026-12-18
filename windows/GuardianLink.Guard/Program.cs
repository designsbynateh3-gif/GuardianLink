using System;
using System.ServiceProcess;

namespace GuardianLink.Guard
{
    internal static class Program
    {
        private static void Main()
        {
            try
            {
                ServiceBase.Run(new ServiceBase[] { new WinProtectCoreService() });
            }
            catch (Exception ex)
            {
                WatchLog.Write("Service failed to run: " + ex);
                throw;
            }
        }
    }
}
