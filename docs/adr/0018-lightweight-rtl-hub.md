# ADR 0018 — Ultra-Lightweight & Modular RTL Hub (Slice 11)

## Baseline (measured 2026-12-19, v3/dev b9c958a, source-level)
- Repo (excl. .git): 5,051,296 bytes; production C# 28,005 lines.
- MainWindow.xaml.cs 3,176 lines, HardwareMonitorService.cs 3,105,
  MainWindow.xaml 1,822; 9 slice views eagerly instantiated in XAML.
- Strings 465 = 465 ar/en. Publish: framework-dependent win-x64,
  no Trim/R2R/SingleFile. Device RAM/CPU/startup/installer numbers
  are manual on Abdelrahman's laptop (not claimed from CI/Linux).

## Decisions (Gemini Phase B + delegated gate)
- SSD TRIM/defrag feature removed: Windows 10/11 schedules TRIM
  weekly itself. No `disk.trim.run`; registry stays 8.
- All 4 legacy elevated commands deleted (--set-approved,
  --measure-boot, --clean-system-temp, --trim) after caller audit;
  replacements are Boot Inspector batch, Benchmarks user-scope
  reader, Smart Cleaner system purge. Old boot-measure cache is
  still read (old data compat); unknown `--` switches exit 11.
- Hub: 7 sections (Smart Care; Clean & Boot; Privacy & Services;
  Gaming & Sleep; Apps; Benchmarks & History; System & Settings),
  WrapPanel nav (RTL mirroring, 44px targets), views created
  lazily on first navigation into ContentControl slots.
- Tray/hidden/minimized: telemetry + process timers stopped and
  LibreHardwareMonitor closed; sensors open lazily on first
  visible fetch. Gaming auto-session is the only background
  exception (its own hook, unchanged).
- No PublishTrimmed (WPF reflection risk), no PublishSingleFile
  (helper/language files), ReadyToRun not enabled: size cost is
  certain, startup gain unmeasured on device — revisit with
  device numbers in Slice 12. CI size gate test asserts publish
  output <= 40MB when TEMPO_PUBLISH_DIR is exported.

## After (this PR)
- ~1,100 lines deleted net; zero eager slice views; zero legacy
  elevated surface; strings 472 = 472.
- Manual still owed: cold start, tray RAM/CPU 60s, window RAM,
  installer size, RTL narrow visual on device.
