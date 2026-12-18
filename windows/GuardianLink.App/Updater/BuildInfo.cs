namespace GuardianLink.App.Updater
{
    /// <summary>
    /// Single source of truth for the Windows app version. build_all.ps1 reads this to name the
    /// update package and write the manifest; bump it on every release that is pushed to the
    /// supervised computer.
    /// </summary>
    public static class BuildInfo
    {
        public const string Version = "2.3.0";
        public const string ProductName = "GuardianLink";
    }
}
