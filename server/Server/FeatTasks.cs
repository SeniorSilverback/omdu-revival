// SPDX-License-Identifier: GPL-3.0-or-later
// Part of OMDU Revival. Free software: see LICENSE.txt.
//
// The game's own achievement counters. The cooked game has a task template (feattasks.<Name>,
// an RTask) for most achievements: kills by minion type, oil damage, Midnight's dash distance,
// scroll resurrections and so on. The game's task tracker (RSingletonManager.TaskTracker) counts
// every task listed in a player's character section ("Tasks=(TaskTemplateName=...)") as an
// RTaskActive object; the hook prints those at the end of the match (GETALL RTaskActive ...) and
// MatchLog keeps each value with the player's stats as Task_<Name>.
//
// The task lists (generic ones for everyone, the rest per hero package) are the retail set as
// recovered by DK's OMDU World (tools/GameLauncherProxy), checked against the feattasks names in
// the game package.
using System;
using System.Collections.Generic;

namespace OMDU.Server;

public static class FeatTasks
{
    static readonly string[] Generic =
    {
        "BronzeCollectUnchainedPickups", "BronzeKillMinionsMidair", "BronzePlaceGuardians", "DamageMinionsWithOil",
        "DealDamageWithGear", "GoldKillBosses", "KillArchers", "KillKobolds", "KillMinions", "KillOgres", "KillOrcs",
        "KillSoldiers", "KillWithBoulders", "KillWithChandeliers", "RiftPointsSaved", "ScrollResurrectTeammates",
        "SilverKillRifts", "SilverKillWithEnvironmentalTraps", "SilverKillWithHazards", "SilverUnchainedDuration",
    };

    // Hero package (the part of the pawn template before the dot) -> its tasks.
    static readonly Dictionary<string, string[]> ByHero = new(StringComparer.OrdinalIgnoreCase)
    {
        ["PawnWeapon_Bionka"] = new[] { "BionkaDestroyRifts", "BionkaKillKobolds", "BionkaSlamItDownKills" },
        ["PawnWeapon_Blackpaw"] = new[] { "BlackpawKillMarkedEnemies", "BlackpawSummonGnolls", "BlackpawUsePounce", "SilverBlackpawPounceKill" },
        ["PawnWeapon_Bloodspike"] = new[] { "BloodspikeBloodbathStacks", "BloodspikeExecuteOgres", "BloodspikeUseFrenzy", "BronzeBloodspikeEatMeals" },
        ["PawnWeapon_Brass"] = new[] { "BrassCoinBags", "BrassKillWithRC", "BrassScrap" },
        ["PawnWeapon_Dobbin"] = new[] { "BronzeDobbinPickupCoinBags", "DobbinDigMineshafts", "DobbinKillWithDynamite" },
        ["PawnWeapon_Hogarth"] = new[] { "BronzeHogarthDealDamageWithCatch", "HogarthGetPassiveStacks" },
        ["PawnWeapon_Ivy"] = new[] { "BronzeIvyKillSnaredEnemies", "IvyDamageMinionsWithPenetratingShot", "IvyPenetratingShotHazardKills" },
        ["PawnWeapon_Warmage"] = new[] { "BronzeMaxDealDamageWithShield", "WarmageKillMinionsWithE", "WarmageStunMinions" },
        ["PawnWeapon_Midnight"] = new[] { "BronzeMidnightStayInvisible", "MidnightDashDistance", "MidnightKillKoboldsWithRC", "MidnightKillStunnedMinions" },
        ["PawnWeapon_Smolder"] = new[] { "BronzeSmolderBurnEnemies", "SmolderDealDamageWithIncinerate", "SmolderKillEnemiesWithNaptha", "SmolderKillWithPassive" },
        ["PawnWeapon_Stinkeye"] = new[] { "BronzeStinkeyeCollectManaPickups", "StinkeyeKillMinionsWithArcaneAnomaly", "StinkeyePlaceTotems" },
        ["PawnWeapon_Zoey"] = new[] { "BronzeZoeyKillWithBookClub", "ZoeyChangeSchools", "ZoeyPetKills", "ZoeyStunYourself" },
        ["PawnWeapon_Deadeye"] = new[] { "DeadeyeDamageMinionsWithBomb", "DeadeyeGainStacks", "DeadeyeUseDash" },
        ["PawnWeapon_Cygnus"] = new[] { "MasterKillEnemiesWithChainLightning", "MasterSummonRifts" },
        ["PawnWeapon_Oziel"] = new[] { "OzielDamageSelfWithLifeTap", "OzielDealDamageWithSurge", "OzielGetSouls" },
        ["PawnWeapon_Sorceress"] = new[] { "SorceressBlink", "SorceressFireTraps", "SorceressKillWithKineticPulse", "SorceressMesmerize" },
        ["PawnWeapon_Temper"] = new[] { "TemperKillWithHazards", "TemperUseExplosion" },
        ["PawnWeapon_Tundra"] = new[] { "TundraFreezeMinions", "TundraKillFrozenMinions", "TundraRollDistance" },
        ["PawnWeapon_HookSword"] = new[] { "YiLinHitEnemiesWithE", "YiLinUseRC" },
    };

    // The character-section lines for a hero (pawn template "PawnWeapon_X.Pawn_X").
    public static IEnumerable<string> Lines(string pawnTemplate)
    {
        foreach (string t in Generic) yield return $"Tasks=(TaskTemplateName=\"feattasks.{t}\")";
        int dot = (pawnTemplate ?? "").IndexOf('.');
        if (dot > 0 && ByHero.TryGetValue(pawnTemplate[..dot], out string[] own))
            foreach (string t in own) yield return $"Tasks=(TaskTemplateName=\"feattasks.{t}\")";
    }
}
