using System.Reflection;
using SPTarkov.Reflection.Patching;
using SPTarkov.Server.Core.Models.Common;
using SPTarkov.Server.Core.Models.Eft.Game;
using SPTarkov.Server.Core.Models.Spt.Location;
using SPTarkov.Server.Core.Models.Spt.Tables;
using SPTarkov.Server.Core.Services.InRaid;

namespace CustomRaidTimes.Patches;

/// <summary>Replaces the scav raid adjustments with the full custom raid time and no simulated start offset.</summary>
public class ScavRaidTimePatch : AbstractPatch
{
    private static LocationTable? _locationTable;

    public ScavRaidTimePatch(LocationTable locationTable)
    {
        _locationTable = locationTable;
    }

    protected override MethodBase GetTargetMethod()
    {
        return typeof(RaidTimeAdjustmentService).GetMethod(nameof(RaidTimeAdjustmentService.GetRaidAdjustments))!;
    }

    [PatchPostfix]
    public static void Postfix(ref RaidChanges __result, MongoId sessionId, GetRaidTimeRequest request)
    {
        if (_locationTable == null)
        {
            return;
        }

        var location = _locationTable.GetLocation(request.Location?.ToLowerInvariant() ?? "");
        if (location?.Base == null)
        {
            return;
        }

        // Override the result to use our custom raid time.
        __result.RaidTimeMinutes = location.Base.EscapeTimeLimit ?? __result.RaidTimeMinutes;
        __result.SimulatedRaidStartSeconds = 0;
        __result.DynamicLootPercent = 100;
        __result.StaticLootPercent = 100;
        __result.NewSurviveTimeSeconds = __result.OriginalSurvivalTimeSeconds;
        __result.ExitChanges = [];
    }
}
