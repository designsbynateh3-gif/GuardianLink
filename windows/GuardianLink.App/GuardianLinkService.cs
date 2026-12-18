using System;
using System.ServiceProcess;
using GuardianLink.App.Filtering;
using GuardianLink.App.Monitoring;
using GuardianLink.App.Network;
using GuardianLink.App.Policy;
using GuardianLink.App.Storage;

namespace GuardianLink.App
{
    public class GuardianLinkService : ServiceBase
    {
        private ProcessMonitor? _processMonitor;
        private ApiServer? _apiServer;
        private VoiceRelay? _voiceRelay;
        private VideoRelay? _videoRelay;
        private MdnsAdvertiser? _mdnsAdvertiser;
        private Monitoring.FileActivityMonitor? _fileActivityMonitor;

        public GuardianLinkService()
        {
            ServiceName = "GuardianLinkService";
        }

        protected override void OnStart(string[] args)
        {
            Database.EnsureCreated();
            AppRuleRepository.SeedDefaults();
            ProfanityEngine.SeedDefaults();
            // Website categories default to Blocked; the hosts layer below then pre-blocks them.
            Filtering.ContentCategories.SeedDefaults();
            // If the service is hosting enforcement, sync the bedtime internet block on start.
            Policy.BedtimePolicy.ReconcileOnStartup();

            _processMonitor = new ProcessMonitor();
            _processMonitor.Start();

            _apiServer = new ApiServer();
            _apiServer.Start();

            // Keep the same remote surface the tray app exposes: voice/video relays and
            // mDNS discovery, so Android features work identically under either host.
            _voiceRelay = new VoiceRelay();
            _voiceRelay.Start();

            _videoRelay = new VideoRelay();
            _videoRelay.Start();

            _mdnsAdvertiser = new MdnsAdvertiser();
            _mdnsAdvertiser.Start();

            _fileActivityMonitor = new Monitoring.FileActivityMonitor();
            _fileActivityMonitor.Start();
        }

        protected override void OnStop()
        {
            _processMonitor?.Stop();
            _apiServer?.Stop();
            _voiceRelay?.Dispose();
            _videoRelay?.Dispose();
            _mdnsAdvertiser?.Dispose();
            _fileActivityMonitor?.Stop();
        }
    }
}
