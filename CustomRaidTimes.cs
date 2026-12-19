using CustomRaidTimes.Models;
using CustomRaidTimes.Patches;
using CustomRaidTimes.Services;
using SPTarkov.Common.Models.Logging;
using SPTarkov.DI.Annotations;
using SPTarkov.Server.Core.DI;
using SPTarkov.Server.Core.Helpers.Server;
using SPTarkov.Server.Core.Models.Eft.Common;
using SPTarkov.Server.Core.Models.Enums;
using SPTarkov.Server.Core.Models.Spt.Mod;
using SPTarkov.Server.Core.Models.Spt.Tables;
using SPTarkov.Server.Web;

namespace CustomRaidTimes;

public record ModMetadata : IModMetadata, IModBlazorMetadata
{
    public string ModGuid { get; init; } = "com.refringe.customraidtimes";
    public string Name { get; init; } = "CustomRaidTimes";
    public string Author { get; init; } = "Refringe";
    public List<string>? Contributors { get; init; }
    public SemanticVersioning.Version Version { get; init; } = new("2.1.0");
    public SemanticVersioning.Range SptVersion { get; init; } = new("~4.1.0");
    public bool HasPrepatcher { get; init; }

    public List<string>? Incompatibilities { get; init; }
    public Dictionary<string, SemanticVersioning.Range>? ModDependencies { get; init; }
    public string? Url { get; init; } = "https://github.com/refringe/spt-custom-raid-times";
    public string License { get; init; } = "MIT";

    public string? WWWRootUrl { get; init; }
    public string? HomePage { get; init; } = "/custom-raid-times";
    public string? HomePageDescription { get; init; } = "Configure raid times and train schedules.";
}

[Injectable(TypePriority = OnLoadOrder.SaveCallbacks - 1)]
public class CustomRaidTimesPlugin(
    ISptLogger<CustomRaidTimesPlugin> logger,
    LocationTable locationTable,
    ConfigService configService,
    HttpServerHelper httpServerHelper
) : IOnLoad
{
    // Train schedule constants
    private const int AnimateSec = 97;
    private const int MinWaitSec = 60;
    private const int BufferSec = 300;
    private const int RandomWaitMinMinutes = 5;
    private const int RandomWaitMaxMinutes = 14;
    private const int ArriveRandomRangeSec = 300;
    private const double BufferAdjustmentMaxPercent = 0.65;
    private const double BufferAdjustmentMinPercent = 0.2;

    public Task OnLoadAsync(CancellationToken cancellationToken)
    {
        var config = configService.Config;

        if (!config.General.Enabled)
        {
            logger.Warning($"[CustomRaidTimes] Mod is disabled in the configuration file.");
            return Task.CompletedTask;
        }

        if (config.RaidTimes.OverrideScav)
        {
            new ScavRaidTimePatch(locationTable).Enable();
            if (config.General.Debug)
            {
                logger.Info($"[CustomRaidTimes] Scav raid time override enabled.");
            }
        }

        ProcessAllLocations();

        var backendUrl = httpServerHelper.GetBackendUrl().Replace("://0.0.0.0", "://127.0.0.1");
        logger.Info($"[CustomRaidTimes] Web config: {backendUrl}/custom-raid-times");

        return Task.CompletedTask;
    }

    /// <summary>
    /// Reloads configuration from disk and reprocesses all locations. Called by the match-end hook.
    /// </summary>
    public void ReloadAndProcess()
    {
        configService.ReloadFromDisk();
        ApplyConfig();
    }

    /// <summary>
    /// Reprocesses all locations using the current in-memory config. Called after web UI saves.
    /// </summary>
    public void ApplyConfig()
    {
        var config = configService.Config;
        if (!config.General.Enabled)
        {
            return;
        }

        if (config.General.Debug)
        {
            logger.Info($"[CustomRaidTimes] Reprocessing raid times.");
        }

        ProcessAllLocations();
    }

    private void ProcessAllLocations()
    {
        var config = configService.Config;
        var locations = locationTable.GetDictionary();

        foreach (var (locationKey, (configKey, label)) in ModConfig.LocationMap)
        {
            if (!locations.TryGetValue(locationKey, out var location))
            {
                continue;
            }

            var locationBase = location.Base;
            var originalTime = locationBase.EscapeTimeLimit;

            // Resolve the raid time from config
            var timeSetting = config.RaidTimes.OverrideAll
                ? config.RaidTimes.Override
                : config.RaidTimes.CustomTimes.GetValueOrDefault(configKey, new TimeSetting());

            var newTime = timeSetting.Resolve();
            locationBase.EscapeTimeLimit = newTime;

            if (config.General.Debug && newTime != (int?)originalTime)
            {
                logger.Info($"[CustomRaidTimes] {label} raid time changed from {originalTime} to {newTime} minutes.");
            }

            // Adjust train schedule for exits with train passage requirement
            AdjustTrainSchedule(locationBase, config, label);
        }

        logger.Success($"[CustomRaidTimes] Raid times have been successfully adjusted.");
    }

    #region Train Schedule

    private void AdjustTrainSchedule(LocationBase locationBase, ModConfig config, string humanName)
    {
        foreach (var exit in locationBase.Exits)
        {
            if (exit.PassageRequirement != RequirementState.Train)
            {
                continue;
            }

            AdjustTrainExit(exit, locationBase, config, humanName);
        }
    }

    private void AdjustTrainExit(Exit exit, LocationBase locationBase, ModConfig config, string humanName)
    {
        var raidTimeSec = (locationBase.EscapeTimeLimit ?? 0) * 60;
        var trainExtractWaitSec = exit.ExfiltrationTime ?? 0;

        // Calculate train schedule
        var trainWaitSec = (double)GetRandomTrainWaitTime();
        var (trainArriveEarliest, trainArriveLatest) = GetInitialTrainArrivalTimes(
            raidTimeSec,
            trainExtractWaitSec,
            trainWaitSec
        );

        if (!config.TrainSchedule.Auto)
        {
            // Static scheduling: use config values, validate the latest arrival
            trainArriveEarliest = config.TrainSchedule.Static.ArriveEarliestMinutes * 60;
            trainArriveLatest = config.TrainSchedule.Static.ArriveLatestMinutes * 60;
            trainWaitSec = config.TrainSchedule.Static.TrainWaitSeconds;

            var calculatedLatestArrival = GetLatestTrainArrivalTime(raidTimeSec, trainExtractWaitSec, trainWaitSec);
            if (trainArriveLatest > calculatedLatestArrival)
            {
                trainArriveLatest = calculatedLatestArrival;
            }
        }

        // Ensure earliest arrival is not negative
        if (trainArriveEarliest < 0)
        {
            trainArriveEarliest = 0;
        }

        // If the latest arrival is invalid, reduce the wait time until it fits
        if (trainArriveLatest <= 0)
        {
            (trainArriveEarliest, trainArriveLatest, trainWaitSec) = AdjustForLateTrain(
                trainWaitSec,
                raidTimeSec,
                trainExtractWaitSec
            );
            if (trainArriveLatest < 0)
            {
                logger.Warning(
                    $"[CustomRaidTimes] {humanName} Train Schedule - Train cannot depart before the end of the raid. Raid time is too short."
                );
            }
        }

        // If auto and enough buffer time, shift the earliest arrival earlier (65%-20% of available time)
        if (config.TrainSchedule.Auto && trainArriveEarliest > BufferSec)
        {
            trainArriveEarliest -= GetAdjustmentTime(trainArriveEarliest);
        }

        // Apply the new train times
        exit.MinTime = trainArriveEarliest;
        exit.MaxTime = trainArriveLatest;
        exit.Count = (int)trainWaitSec;

        if (!config.General.Debug)
        {
            return;
        }

        var earliestMin = (trainArriveEarliest / 60).ToString("F2");
        var latestMin = (trainArriveLatest / 60).ToString("F2");
        var waitMin = (trainWaitSec / 60).ToString("F2");
        logger.Info(
            $"[CustomRaidTimes] {humanName} Train Schedule - Earliest: {earliestMin} min, Latest: {latestMin} min, Wait: {waitMin} min."
        );
    }

    private static (double Earliest, double Latest) GetInitialTrainArrivalTimes(
        double raidTimeSec,
        double trainExtractWaitSec,
        double trainWaitSec
    )
    {
        var latestArrival = GetLatestTrainArrivalTime(raidTimeSec, trainExtractWaitSec, trainWaitSec);
        var earliestArrival = latestArrival - ArriveRandomRangeSec;

        if (latestArrival > 0 && earliestArrival < 0)
        {
            earliestArrival = 0;
        }

        return (earliestArrival, latestArrival);
    }

    private static (double Earliest, double Latest, double WaitSec) AdjustForLateTrain(
        double trainWaitSec,
        double raidTimeSec,
        double trainExtractWaitSec
    )
    {
        var adjustedWaitSec = trainWaitSec;
        double latestArrival;

        do
        {
            adjustedWaitSec--;
            latestArrival = GetLatestTrainArrivalTime(raidTimeSec, trainExtractWaitSec, adjustedWaitSec);
        } while (latestArrival < 0 && adjustedWaitSec > MinWaitSec);

        return (0, latestArrival, adjustedWaitSec);
    }

    /// <summary>
    /// Generate a random train wait time (in seconds).
    /// </summary>
    private static int GetRandomTrainWaitTime()
    {
        return Random.Shared.Next(RandomWaitMinMinutes, RandomWaitMaxMinutes) * 60;
    }

    private static double GetLatestTrainArrivalTime(double raidTimeSec, double trainExtractWaitSec, double trainWaitSec)
    {
        return raidTimeSec - AnimateSec - trainExtractWaitSec - trainWaitSec;
    }

    /// <summary>
    /// Calculates a random time shift (20%-65% of available time) for the earliest arrival.
    /// </summary>
    private static double GetAdjustmentTime(double trainArriveEarliest)
    {
        var adjustmentPercentage =
            Random.Shared.NextDouble() * (BufferAdjustmentMaxPercent - BufferAdjustmentMinPercent)
            + BufferAdjustmentMinPercent;
        return Math.Floor(trainArriveEarliest * adjustmentPercentage);
    }

    #endregion
}
