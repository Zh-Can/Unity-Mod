using HarmonyLib;
using Il2Cpp;

namespace LYMod.Patches;

public static class BattleSkip
{
    private static int _storedEnemyCount;
    private static float _storedEnemyTotalHp;
    private static bool _isSkipping = false;

    /// <summary>
    /// 本次战斗是否真的走了"跳过"。只有为 true 时，贡献统计才允许用缓存值覆盖，
    /// 否则正常打完的战斗会被上一次跳过的数据污染。
    /// </summary>
    private static bool _skipStatsValid;

    [HarmonyPatch(typeof(BattleController), nameof(BattleController.StartBattleButtonClicked))]
    public static class StartBattleButtonClickedPatch
    {
        public static void Postfix(BattleController __instance)
        {
            if (__instance == null || !Plugin.Instance.BattleSkipFlag.Value) return;
            
            // 重置跳过状态，确保新战斗可以正常跳过
            _isSkipping = false;
            _skipStatsValid = false;
        }
    }
    
    /// <summary>
    /// 在 Update 中检查战斗状态，当人物就位后显示跳过按钮
    /// </summary>
    [HarmonyPatch(typeof(BattleController), nameof(BattleController.Update))]
    public static class BattleControllerUpdatePatch
    {
        public static void Postfix(BattleController __instance)
        {
            // 严格的空检查
            if (__instance == null) return;
            if (!Plugin.Instance.BattleSkipFlag.Value) return;
            
            // 确保战斗已初始化
            if (!__instance.inited) return;
            
            // 只在战斗准备完成且未跳过时显示按钮
            var battleState = __instance.battleState;
            if (battleState != BattleState.Ready && battleState != BattleState.Fighting) 
                return;
            
            // 确保队伍数据已加载
            var teams = __instance.teams;
            if (teams == null || teams.Count == 0) return;
            
            var skipButton = __instance.battleSkipButton;
            if (skipButton == null) return;
            
            // 如果按钮已经显示，不需要再处理
            if (skipButton.activeSelf) return;
            
            // 安全地获取 RectTransform
            var image = skipButton.GetComponent<UnityEngine.UI.Image>();
            if (image == null) return;
            
            var rect = image.rectTransform;
            if (rect == null) return;
            
            // 修复缩放问题
            if (rect.localScale.x == 0 || rect.localScale.y == 0)
            {
                rect.localScale = new UnityEngine.Vector3(1f, 1f, 1f);
            }
            
            skipButton.SetActive(true);
        }
    }
    

    /// <summary>
    /// 在点击跳过按钮时，直接调用 SureSkipBattle 跳过战斗
    /// </summary>
    [HarmonyPatch(typeof(BattleController), nameof(BattleController.BattleSkipButtonClicked))]
    public static class BattleSkipButtonClickedPatch
    {
        public static void Prefix(BattleController __instance)
        {
            if (__instance == null) return;
            if (!Plugin.Instance.BattleSkipFlag.Value) return;
            
            // 防止重复点击
            if (_isSkipping) return;
            _isSkipping = true;
            
            // 清除 noSkip 标志
            __instance.noSkip = false;
        }
    }

    [HarmonyPatch(typeof(BattleController), nameof(BattleController.SureSkipBattle))]
    public static class SureSkipBattlePatch
    {
        public static void Prefix(BattleController __instance)
        {
            if (__instance == null) return;
            
            var playerTeamID = __instance.GetPlayerControlTeamID();
            GetEnemyInfo(__instance, playerTeamID, out var enemyCount, out var enemyTotalHP);
            _storedEnemyCount = enemyCount;
            _storedEnemyTotalHp = enemyTotalHP;

            // 不能只写 playerBattleUnit：跳过时它可能还没赋值（为 null），
            // 结算就会读到 0，表现成"不显示伤害/击败人数"。
            // 这里遍历玩家队伍，按 playerControl 找真正的玩家单位；
            // 全自动战斗中没人 playerControl 时，退化为队伍第一个非召唤单位。
            _skipStatsValid = true;
            ApplySkipStats(__instance, playerTeamID);

            if (Plugin.Instance.BattleSkipAddExpFlag.Value)
            {
                var teams = __instance.teams;
                if (teams == null) return;
                
                foreach (var team in teams)
                {
                    if (team == null) continue;
                    
                    var battleUnits = team.battleUnits;
                    if (battleUnits == null) continue;
                    
                    foreach (var unit in battleUnits)
                    {
                        if (unit == null || unit.heroData == null || unit.summonSourceHero != null) continue;
                        unit.heroData.AutoGetFightExp();
                    }
                }
            }
        }
    }

    /// <summary>
    /// 把"秒杀全部敌人"的统计写进玩家单位的 battleInfo。
    /// 结算界面读的是 BattleUnit.battleInfo，写错对象或对象为 null 就会显示 0。
    /// </summary>
    private static void ApplySkipStats(BattleController bc, int playerTeamID)
    {
        var teams = bc.teams;
        if (teams == null) return;

        BattleUnit fallback = null;
        var wrotePlayerControl = false;

        foreach (var team in teams)
        {
            if (team == null || team.ID != playerTeamID) continue;

            var units = team.battleUnits;
            if (units == null) continue;

            foreach (var unit in units)
            {
                if (unit == null || unit.summonSourceHero != null) continue;

                if (unit.playerControl)
                {
                    WriteUnitStats(unit);
                    wrotePlayerControl = true;
                }
                else if (fallback == null)
                {
                    fallback = unit;
                }
            }
        }

        // 全自动/跳过时可能没有任何单位被标记为玩家控制，兜底写队伍第一个单位
        if (!wrotePlayerControl && fallback != null)
        {
            WriteUnitStats(fallback);
        }
    }

    private static void WriteUnitStats(BattleUnit unit)
    {
        if (unit == null) return;

        if (unit.battleInfo == null) unit.battleInfo = new BattleInfoData();

        unit.battleInfo.makeDamage = _storedEnemyTotalHp;
        unit.battleInfo.takeDamage = 0f;
        unit.battleInfo.enemyKilled = _storedEnemyCount;
        unit.battleInfo.enemyKillScorePercent = _storedEnemyTotalHp;
    }

    private static void GetEnemyInfo(BattleController bc, int playerTeamID, out int enemyCount, out float enemyTotalHP)
    {
        enemyCount = 0;
        enemyTotalHP = 0f;

        var teams = bc.teams;
        if (teams == null)
        {
            return;
        }

        foreach (var team in teams)
        {
            if (team == null || team.ID == playerTeamID) continue;

            var units = team.battleUnits;
            if (units == null) continue;

            foreach (var unit in units)
            {
                // 跳过召唤物（summonSourceHero != null 表示是召唤物）
                if (unit == null || unit.heroData == null || unit.summonSourceHero != null) continue;
                enemyCount++;
                enemyTotalHP += unit.heroData.maxhp;
            }
        }
    }

    [HarmonyPatch(typeof(BattleController), nameof(BattleController.CountPlayerBattleScore))]
    public static class CountPlayerBattleScorePatch
    {
        public static void Postfix(BattleController __instance, float enemyTotalScore, ref bool heroWin, ref float __result)
        {
            if (!Plugin.Instance.BattleSkipFlag.Value) return;
            if (heroWin) __result = 100f;

        }
    }

    [HarmonyPatch(typeof(BattleController), nameof(BattleController.CountHeroBattleContribution))]
    public static class CountHeroBattleContributionPatch
    {
        public static void Prefix(BattleController __instance, BattleUnit targetUnit, bool win)
        {
            if (!Plugin.Instance.BattleSkipFlag.Value) return;

            // 只有本次真的是跳过，才用缓存值覆盖；否则正常战斗会显示上一次跳过的数据
            if (!_skipStatsValid) return;
            
            // 跳过召唤物（summonSourceHero != null 表示是召唤物）
            if (targetUnit == null || targetUnit.summonSourceHero != null) return;
            if (targetUnit.battleInfo == null) targetUnit.battleInfo = new BattleInfoData();

            // 玩家单位靠 playerControl 认，不能只认 heroID == 0（玩家的 heroID 不一定是 0）
            if (!targetUnit.playerControl && (targetUnit.heroData == null || targetUnit.heroData.heroID != 0))
                return;

            WriteUnitStats(targetUnit);
        }
    }
    
    /// <summary>
    /// 战斗结束时重置跳过状态
    /// </summary>
    [HarmonyPatch(typeof(BattleController), nameof(BattleController.BattleEnd))]
    public static class BattleEndPatch
    {
        public static void Postfix()
        {
            // 注意：不要在这里清 _skipStatsValid。
            // BattleEnd 可能早于结算里的 CountHeroBattleContribution 执行，
            // 清了标记会导致结算读不到跳过统计。标记留到下一场战斗开始时重置。
            _isSkipping = false;
        }
    }

  
}