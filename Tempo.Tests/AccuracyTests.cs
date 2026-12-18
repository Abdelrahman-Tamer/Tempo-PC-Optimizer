using System;
using System.Collections.Generic;
using System.Linq;
using System.Net.NetworkInformation;
using Tempo.Services;
using Xunit;

namespace Tempo.Tests
{
    // P2 #19/#20/#22: displayed numbers and labels must match reality.
    // All seams under test are pure functions, so these run anywhere.
    public class AccuracyTests
    {
        [Fact]
        public void RamPercent_UsesTotalRamAsDenominator()
        {
            // 4 GB process on a 16 GB machine is 25% of total RAM,
            // regardless of how much RAM happens to be used right now.
            // (The old code destructured GetRamMetrics wrong and divided
            // by used RAM, inflating every percentage.)
            Assert.Equal(25.0, HardwareMonitorService.RamPercentOfTotal(
                processMb: 4 * 1024, totalMb: 16 * 1024));
            Assert.Equal(12.5, HardwareMonitorService.RamPercentOfTotal(
                processMb: 2 * 1024, totalMb: 16 * 1024));
            Assert.Equal(0.0, HardwareMonitorService.RamPercentOfTotal(
                processMb: 1024, totalMb: 0));
        }

        [Fact]
        public void NetworkThroughput_VpnPlusPhysical_CountsTrafficOnce()
        {
            // Traffic through a VPN tunnel crosses both the tunnel
            // adapter and the physical NIC; summing both double-counts.
            var samples = new[]
            {
                new NicSample("Ethernet", "Realtek PCIe GbE",
                    NetworkInterfaceType.Ethernet, true, 1_000_000, 500_000),
                new NicSample("WireGuard Tunnel", "WireGuard Tunnel",
                    NetworkInterfaceType.Tunnel, true, 1_000_000, 500_000),
                new NicSample("Tailscale", "Tailscale Tunnel",
                    NetworkInterfaceType.Tunnel, true, 1_000_000, 500_000),
                new NicSample("vEthernet (WSL)", "Hyper-V Virtual Ethernet Adapter",
                    NetworkInterfaceType.Ethernet, true, 1_000_000, 500_000),
                new NicSample("Loopback", "Software Loopback Interface",
                    NetworkInterfaceType.Loopback, true, 9_000_000, 9_000_000),
                new NicSample("Wi-Fi", "Intel Wi-Fi 6",
                    NetworkInterfaceType.Wireless80211, false, 7_000_000, 7_000_000),
            };

            var (recv, sent) = HardwareMonitorService.SelectThroughputTotals(samples);

            Assert.Equal(1_000_000, recv);
            Assert.Equal(500_000, sent);
        }

        [Fact]
        public void CleanupResult_NoOperationsPerformed_DoesNotClaimSuccess()
        {
            var none = CleanupResult.FromOperations(
                "Browser Cache Flush", operationsPerformed: 0,
                reclaimedBytes: 0, deletedFiles: 0, skippedFiles: 0,
                message: "Nothing to clean");
            Assert.False(none.Success);

            var some = CleanupResult.FromOperations(
                "Browser Cache Flush", operationsPerformed: 3,
                reclaimedBytes: 1024, deletedFiles: 3, skippedFiles: 0,
                message: "Cleaned");
            Assert.True(some.Success);

            // Freed RAM attribution: an unrelated jump in available
            // memory must not be credited to the trim. Only the rise
            // up to the trimmed working-set total is attributable.
            Assert.Equal(300, CleanupService.AttributableFreedBytes(
                availBefore: 1000, availAfter: 5000, trimmedWorkingSetBytes: 300));
            Assert.Equal(0, CleanupService.AttributableFreedBytes(
                availBefore: 1000, availAfter: 900, trimmedWorkingSetBytes: 300));
        }

        [Fact]
        public void TopFiles_AreActuallySortedDescending()
        {
            var files = new List<(string Name, long Size)>
            {
                ("small.tmp", 10), ("huge.tmp", 9000), ("mid.tmp", 500),
                ("tiny.tmp", 1), ("big.tmp", 4000), ("a.tmp", 100),
                ("b.tmp", 200), ("c.tmp", 300), ("d.tmp", 400),
                ("e.tmp", 600), ("f.tmp", 700), ("g.tmp", 800),
            };

            var top = CleanupService.TopBySizeDescending(files, f => f.Size, count: 10);

            Assert.Equal(10, top.Count);
            Assert.Equal("huge.tmp", top[0].Name);
            Assert.Equal("big.tmp", top[1].Name);
            Assert.True(top.Zip(top.Skip(1), (a, b) => a.Size >= b.Size).All(x => x),
                "top list must be sorted descending by size");
            Assert.DoesNotContain(top, f => f.Name == "tiny.tmp");
        }

        [Fact]
        public void DriveAction_Hdd_LabelsDefrag_Ssd_LabelsRetrim()
        {
            // The label must match the defrag.exe command actually run:
            // HDD = traditional defrag (/D), SSD = retrim (/L).
            var hdd = CleanupService.DriveActionFor("HDD");
            Assert.Equal("Defrag", hdd.Label);
            Assert.Equal("/D", hdd.DefragArgument);

            var ssd = CleanupService.DriveActionFor("SSD");
            Assert.Equal("Retrim", ssd.Label);
            Assert.Equal("/L", ssd.DefragArgument);

            // Unknown media type: no action is offered or executed.
            var unknown = CleanupService.DriveActionFor("Unknown");
            Assert.Equal("", unknown.Label);
            Assert.Equal("", unknown.DefragArgument);
        }
    }
}
