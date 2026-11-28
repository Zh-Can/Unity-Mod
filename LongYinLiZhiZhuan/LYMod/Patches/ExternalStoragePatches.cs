using System;
using System.Collections.Generic;
using HarmonyLib;
using Il2Cpp;
using LYMod.Helpers;

namespace LYMod.Patches;

// 藏宝阁（ExternalStorage）禁止放入「自创武学秘籍」。
// 游戏判定条件：item.type == Book && BookData.skillID >= GlobalData.CustomSkillIDStart
//（自创武学的 id 是从 20000 开始往后分配的）。
//
// 做法：在判定执行期间把 GlobalData.CustomSkillIDStart 临时抬到 int.MaxValue，
// 让"skillID >= 起始 id"恒为 false；方法结束（含异常）立刻还原。
// 物品自身的 skillID 完全不动，存档里保存的仍是真实 id。
//
// 另一个问题：藏宝阁是全局单文件，自创武学定义只在单个存档里。
// 所以放入时把定义导出到 UserData/ExternalStorage/<skillID>.bin，
// 读档时再重建到当前存档（见下方 Reconcile）。
public class ExternalStoragePatches
{
    private static int _savedIdStart = -1;
    private static int _raiseDepth;
    private static int _customIdStart;

    /// <summary>
    /// 自创武学 id 的起点（默认 20000）。
    ///
    /// 不能直接读 GlobalData.CustomSkillIDStart：放入藏宝阁期间我们把它临时抬到 int.MaxValue，
    /// 而游戏的"写盘"就发生在那个窗口里（ItemIntoExternalStorage 末尾会 SaveExternalStorageData），
    /// 直接读会把所有书都判成"静态武学"（id &lt; start）从而跳过导出。
    /// 所以这里缓存一份真实值，窗口内不缓存。
    /// </summary>
    private static int CustomIdStart
    {
        get
        {
            if (_customIdStart > 0) return _customIdStart;
            if (_raiseDepth > 0) return 20000;   // 抬高窗口内不缓存，用已知默认值

            try
            {
                var v = GlobalData.CustomSkillIDStart;
                if (v > 0 && v != int.MaxValue) _customIdStart = v;
            }
            catch
            {
                // 读不到就用默认值
            }

            return _customIdStart > 0 ? _customIdStart : 20000;
        }
    }

    /// <summary>抬高起始 id，让自创秘籍通过检查。可重入：嵌套调用只抬一次、只在最外层还原。</summary>
    private static void Raise()
    {
        try
        {
            if (!Plugin.Instance.CustomSkillIntoShowRoomFlag.Value) return;

            _raiseDepth++;
            if (_savedIdStart >= 0) return;   // 已经抬过了，只记层数

            _savedIdStart = GlobalData.CustomSkillIDStart;
            GlobalData.CustomSkillIDStart = int.MaxValue;
        }
        catch (Exception ex)
        {
            Plugin.LOG.Warning("[LYMod] 藏宝阁自创武学限制处理失败: " + ex.Message);
        }
    }

    /// <summary>把起始 id 还原成游戏原值（只在最外层调用结束时执行）。</summary>
    private static void Restore()
    {
        try
        {
            if (_raiseDepth > 0) _raiseDepth--;
            if (_raiseDepth > 0) return;      // 外层还没返回，继续维持抬高状态
            if (_savedIdStart < 0) return;

            GlobalData.CustomSkillIDStart = _savedIdStart;
            _savedIdStart = -1;
        }
        catch (Exception ex)
        {
            // 还原失败也不能影响主流程，只记日志
            Plugin.LOG.Warning("[LYMod] 还原 CustomSkillIDStart 失败: " + ex.Message);
        }
    }

    // 选中物品后、弹"确认要将这#name#复制到藏宝阁内吗？"之前的那道判定
    [HarmonyPrefix]
    [HarmonyPatch(typeof(PlotController), nameof(PlotController.ItemIntoExternalStorageChoosen))]
    public static void PlotController_ItemIntoExternalStorageChoosen_Prefix() => Raise();

    [HarmonyFinalizer]
    [HarmonyPatch(typeof(PlotController), nameof(PlotController.ItemIntoExternalStorageChoosen))]
    public static Exception PlotController_ItemIntoExternalStorageChoosen_Finalizer(Exception __exception)
    {
        Restore();
        return __exception;
    }

    // 真正写入藏宝阁数据时的判定（原版命中只打日志然后 return，不写入）
    [HarmonyPrefix]
    [HarmonyPatch(typeof(GameDataController), nameof(GameDataController.ItemIntoExternalStorage))]
    public static void GameDataController_ItemIntoExternalStorage_Prefix() => Raise();

    [HarmonyFinalizer]
    [HarmonyPatch(typeof(GameDataController), nameof(GameDataController.ItemIntoExternalStorage))]
    public static Exception GameDataController_ItemIntoExternalStorage_Finalizer(Exception __exception)
    {
        Restore();
        return __exception;
    }

    /// <summary>
    /// 藏宝阁价值容量。原版 = 500 × (展示类建筑数 + 8)，装不下更贵的物品时列表里直接看不到。
    /// 开关打开时锁成 1 亿，等于取消容量限制。
    /// </summary>
    [HarmonyPostfix]
    [HarmonyPatch(typeof(GameDataController), nameof(GameDataController.GetExternalStorageMaxValue))]
    public static void GameDataController_GetExternalStorageMaxValue_Postfix(GameDataController __instance, ref int __result)
    {
        if (__instance == null) return;
        if (!Plugin.Instance.ExternalStorageFlag.Value) return;

        __result = 100000000;
    }

    /// <summary>
    /// 隐藏风险：游戏查自创武学是 `customSkills[skillID]` 直接取值，键不存在就抛
    /// KeyNotFoundException（藏宝阁里残留别的存档的书、或注入还没跑到时都会这样）。
    /// 这里先按 sidecar 现场补，补不上就给占位武功，保证界面不刷异常。
    /// 静态武学（id &lt; 20000）原样放行。
    /// </summary>
    [HarmonyPrefix]
    [HarmonyPatch(typeof(GameDataController), nameof(GameDataController.GetSkillDataBase))]
    public static bool GameDataController_GetSkillDataBase_Prefix(int skillID, ref KungfuSkillData __result)
    {
        if (skillID < CustomIdStart) return true;

        var dict = GameController.Instance?.worldData?.customSkills;
        if (dict != null && dict.ContainsKey(skillID)) return true;

        var def = ExternalStorageDefStore.Load(skillID);
        if (def?.skillData != null && dict != null)
        {
            // 只在"藏宝阁里确实还有这本书"时才补：否则销毁后残留的 .bin
            // 会在任意 UI 查询时把武学又塞回去，看着像自动注入
            if (!StorageHasCustomBook(skillID))
            {
                __result = Placeholder(skillID);
                return false;
            }

            def.skillData.skillID = skillID;
            dict[skillID] = def;
            Plugin.LOG.Msg($"[LYMod] 按需补入自创武学: id={skillID} name={def.skillData.name}");
            return true;
        }

        __result = Placeholder(skillID);
        return false;
    }

    private static readonly Dictionary<int, KungfuSkillData> _placeholders = new();

    /// <summary>查不到定义时给一个占位武功，界面显示"未知武学(id)"而不是抛异常</summary>
    private static KungfuSkillData Placeholder(int skillID)
    {
        if (_placeholders.TryGetValue(skillID, out var cached)) return cached;

        var sk = new KungfuSkillData();
        sk.skillID = skillID;
        sk.name = $"未知武学({skillID})";

        _placeholders[skillID] = sk;
        if (_placeholders.Count <= 20)
        {
            Plugin.LOG.Warning($"[LYMod] 武学 id={skillID} 在当前存档查不到定义，先用占位显示" +
                               "（多半是藏宝阁残留了别的存档的书，或 .bin 丢失）");
        }

        return sk;
    }

    private static readonly HashSet<int> _storageCustomIds = new();
    private static bool _storageIdsDirty = true;

    /// <summary>藏宝阁里当前存在的自创武学 id（带缓存，写盘/销毁时置脏）。</summary>
    private static bool StorageHasCustomBook(int skillID)
    {
        if (_storageIdsDirty) RebuildStorageIds();
        return _storageCustomIds.Contains(skillID);
    }

    private static void RebuildStorageIds()
    {
        _storageIdsDirty = false;
        _storageCustomIds.Clear();

        try
        {
            var storage = GameDataController.ExternalStorage;
            if (storage?.allItem == null) return;

            for (var i = 0; i < storage.allItem.Count; i++)
            {
                ItemData item;
                try
                {
                    item = storage.allItem[i];
                }
                catch
                {
                    break;
                }

                if (item == null || item.type != ItemType.Book) continue;
                var id = item.bookData?.skillID ?? 0;
                if (id >= CustomIdStart) _storageCustomIds.Add(id);
            }
        }
        catch
        {
            // 查不到就按"没有"处理，最多显示占位
        }
    }

    /// <summary>
    /// 销毁藏宝阁里的自创秘籍时，把对应的 sidecar 一起删掉，
    /// 否则下次读档/查询会把这门武学重新注入回来。
    /// 用"销毁前后对比"拿被删的 id，不依赖控件里选中的是哪一件。
    /// </summary>
    [HarmonyPrefix]
    [HarmonyPatch(typeof(PlotController), nameof(PlotController.DeleteItemExternalStorageSure))]
    public static void DeleteItemExternalStorageSure_Prefix()
        => _deleteBefore = SnapshotCustomBooks();

    [HarmonyPostfix]
    [HarmonyPatch(typeof(PlotController), nameof(PlotController.DeleteItemExternalStorageSure))]
    public static void DeleteItemExternalStorageSure_Postfix()
    {
        try
        {
            var before = _deleteBefore;
            _deleteBefore = null;

            if (before == null || before.Count == 0) return;
            if (!Plugin.Instance.CustomSkillIntoShowRoomFlag.Value) return;

            var after = SnapshotCustomBooks();
            var removed = new List<string>();

            foreach (var pair in before)
            {
                var stillThere = false;
                foreach (var a in after)
                {
                    if (a.id == pair.id)
                    {
                        stillThere = true;
                        break;
                    }
                }

                if (stillThere) continue;   // 还有别的副本引用同一个 id

                if (ExternalStorageDefStore.Remove(pair.id)) removed.Add(pair.id.ToString());

                // 导出时可能落在"按书名找到的另一个 id"名下，这里一并清掉
                var dict = GameController.Instance?.worldData?.customSkills;
                if (dict != null && !string.IsNullOrEmpty(pair.name))
                {
                    var byName = FindSameSkillIdByName(dict, pair.name);
                    if (byName > 0 && byName != pair.id && ExternalStorageDefStore.Remove(byName))
                    {
                        removed.Add(byName.ToString());
                    }
                }
            }

            if (removed.Count > 0)
            {
                Plugin.LOG.Msg($"[LYMod] 藏宝阁销毁自创秘籍，已删除本地定义: {string.Join(",", removed)}");
            }

            _storageIdsDirty = true;
        }
        catch (Exception ex)
        {
            Plugin.LOG.Warning("[LYMod] 清理销毁秘籍的定义文件失败: " + ex.Message);
        }
    }

    private static List<(int id, string name)> _deleteBefore;

    private static List<(int id, string name)> SnapshotCustomBooks()
    {
        var list = new List<(int, string)>();

        try
        {
            var storage = GameDataController.ExternalStorage;
            if (storage?.allItem == null) return list;

            for (var i = 0; i < storage.allItem.Count; i++)
            {
                ItemData item;
                try
                {
                    item = storage.allItem[i];
                }
                catch
                {
                    break;
                }

                if (item == null || item.type != ItemType.Book) continue;
                var book = item.bookData;
                if (book == null || book.skillID < CustomIdStart) continue;

                list.Add((book.skillID, item.name));
            }
        }
        catch (Exception ex)
        {
            Plugin.LOG.Warning("[LYMod] 统计藏宝阁自创秘籍失败: " + ex.Message);
        }

        return list;
    }

    /// <summary>
    /// 藏宝阁每次写盘时，把当前列表里所有自创武学秘籍的定义导出成 sidecar 文件。
    /// 挂在这里而不是挂 ItemIntoExternalStorage，是因为不论从哪条路径加进来的
    /// （放入、批量、其它 mod），最后都会走这个方法写盘，一处覆盖全部。
    /// </summary>
    [HarmonyPostfix]
    [HarmonyPatch(typeof(GameDataController), nameof(GameDataController.SaveExternalStorageData))]
    public static void GameDataController_SaveExternalStorageData_Postfix()
    {
        try
        {
            _storageIdsDirty = true;   // 藏宝阁内容变了，id 缓存作废

            if (!Plugin.Instance.CustomSkillIntoShowRoomFlag.Value) return;

            var storage = GameDataController.ExternalStorage;
            var wd = GameController.Instance?.worldData;
            var dict = wd?.customSkills;
            if (storage?.allItem == null || dict == null) return;

            var saved = new HashSet<int>();
            var unknownIds = new List<int>();
            var books = 0;
            var customs = 0;

            for (var i = 0; i < storage.allItem.Count; i++)
            {
                ItemData item;
                try
                {
                    item = storage.allItem[i];
                }
                catch
                {
                    break;
                }

                if (item == null || item.type != ItemType.Book) continue;
                books++;

                var book = item.bookData;
                if (book == null) continue;

                var id = book.skillID;
                if (id < CustomIdStart) continue;
                customs++;

                if (!dict.ContainsKey(id))
                {
                    // 本档没有这个 id：可能这门武学在存档里是另一个 id，按书名兜底导出
                    var byName = FindSameSkillIdByName(dict, item.name);
                    if (byName > 0 && saved.Add(byName))
                    {
                        var found = dict[byName];
                        if (ExternalStorageDefStore.Save(byName, found))
                        {
                            Plugin.LOG.Msg($"[LYMod] 按书名导出定义: 书 id={id} → 本档 id={byName} name={found.skillData?.name}");
                        }
                    }
                    else
                    {
                        unknownIds.Add(id);
                    }

                    continue;
                }

                if (!saved.Add(id)) continue;   // 同一个 id 只写一次

                var def = dict[id];
                if (ExternalStorageDefStore.Save(id, def))
                {
                    Plugin.LOG.Msg($"[LYMod] 已导出自创武学定义: id={id} name={def.skillData?.name}");
                }
            }

            Plugin.LOG.Msg($"[LYMod] 藏宝阁写盘: 物品 {storage.allItem.Count}（书 {books}、自创 {customs}）" +
                           $"→ 导出 {saved.Count} 份，未命中 {unknownIds.Count}");

            if (unknownIds.Count > 0)
            {
                var keys = new List<int>();
                foreach (var kv in dict)
                {
                    keys.Add(kv.Key);
                    if (keys.Count >= 20) break;
                }

                Plugin.LOG.Warning($"[LYMod] 这些自创 id 在本档查不到: {string.Join(",", unknownIds)}；" +
                                   $"本档自创 id: {string.Join(",", keys)}");
            }
        }
        catch (Exception ex)
        {
            Plugin.LOG.Warning("[LYMod] 导出自创武学定义失败: " + ex.Message);
        }
    }

    /// <summary>
    /// 唯一的对账入口：读档和新开游戏都会走到这里（两条链的公共末段）。
    ///  - 读档：StartLoadGame → PostLoadFixup → … → GameStartTeleportPlayer(areaID)
    ///  - 新游戏：StartNewGame → Generate* 系列 → StartNewGameSetting → GameStartTeleportPlayer(areaID)
    /// </summary>
    [HarmonyPostfix]
    [HarmonyPatch(typeof(GameController), nameof(GameController.GameStartTeleportPlayer))]
    public static void GameController_GameStartTeleportPlayer_Postfix() => TryReconcile("开局传送");

    /// <summary>worldData 没就绪就跳过；对账本身幂等，重复调用无副作用。</summary>
    private static void TryReconcile(string reason)
    {
        try
        {
            var wd = GameController.Instance?.worldData;
            if (wd == null)
            {
                Plugin.LOG.Msg($"[LYMod] 藏宝阁对账跳过：worldData 还没就绪（{reason}）");
                return;
            }

            Reconcile(wd, reason);
        }
        catch (Exception ex)
        {
            Plugin.LOG.Warning($"[LYMod] 藏宝阁定义同步失败（{reason}）: " + ex.Message);
        }
    }

    /// <summary>
    /// 把藏宝阁里每本自创秘籍对到当前存档的 customSkills：
    ///  - id 空闲 → 直接把定义注入原 id，书不用改（跨存档来回走也不漂移）
    ///  - id 被别的武学占了 → 用 AddCustomSkill 分配新 id，改写书的 skillID
    ///  - 找不到定义 → 从藏宝阁移除并记 orphans.log，避免虚空物品/崩溃
    /// </summary>
    private static void Reconcile(WorldData wd, string reason)
    {
        if (!Plugin.Instance.CustomSkillIntoShowRoomFlag.Value) return;

        var storage = GameDataController.ExternalStorage;
        var dict = wd.customSkills;
        if (storage?.allItem == null || dict == null) return;

        var remap = new Dictionary<int, int>();   // 旧 id → 新 id（同一份定义被多本书引用时复用）
        var injected = 0;
        var remapped = 0;
        var orphans = 0;
        var books = 0;
        var customs = 0;
        var dirty = false;
        var total = storage.allItem.Count;   // 先记下来：循环里会移除孤儿，末尾再读 Count 会变小

        for (var i = storage.allItem.Count - 1; i >= 0; i--)
        {
            ItemData item;
            try
            {
                item = storage.allItem[i];
            }
            catch
            {
                break;
            }

            if (item == null || item.type != ItemType.Book) continue;
            books++;

            var book = item.bookData;
            if (book == null) continue;

            var id = book.skillID;

            if (id < CustomIdStart)
            {
                // 静态武学：数据表里查不到说明这本书已经坏了（跨版本/被改过），
                // 留着只会让 UI 抛 KeyNotFoundException，这里按孤儿处理
                var table = GameDataController.Instance?.kungfuSkillDataBase;
                if (table != null && !table.ContainsKey(id))
                {
                    ExternalStorageDefStore.WriteOrphan(id, item.name);
                    ExternalStorageDefStore.SaveOrphanItem(id, item);
                    storage.LoseItem(item, false);
                    orphans++;
                    dirty = true;
                }

                continue;
            }

            customs++;

            CustomSkillData current = null;
            if (dict.ContainsKey(id)) current = dict[id];

            var def = ExternalStorageDefStore.Load(id);

            if (def == null)
            {
                // 本存档里这个 id 对应的就是这本书的武学 → 只是没导出过，补一份 sidecar
                if (current?.skillData != null && current.skillData.name == item.name)
                {
                    if (ExternalStorageDefStore.Save(id, current))
                    {
                        Plugin.LOG.Msg($"[LYMod] 补导出自创武学定义: id={id} name={current.skillData.name}");
                    }

                    injected++;
                    continue;
                }

                // id 对不上名（同号是本档的另一门武学）或本档根本没这个 id → 按书名找
                var byName = FindSameSkillIdByName(dict, item.name);
                if (byName > 0)
                {
                    var found = dict[byName];
                    ExternalStorageDefStore.Save(byName, found);   // 定义存到 byName 名下

                    if (byName != id)
                    {
                        book.skillID = byName;
                        remapped++;
                        dirty = true;
                    }
                    else
                    {
                        injected++;
                    }

                    continue;
                }

                if (remap.TryGetValue(id, out var mapped))
                {
                    book.skillID = mapped;
                    dirty = true;
                    continue;
                }

                ExternalStorageDefStore.WriteOrphan(id, item.name);
                ExternalStorageDefStore.SaveOrphanItem(id, item);
                storage.LoseItem(item, false);
                orphans++;
                dirty = true;
                continue;
            }

            if (current != null && SameSkill(current, def)) continue;   // 已经是同一门武学

            if (def.skillData == null)
            {
                ExternalStorageDefStore.WriteOrphan(id, item.name);
                ExternalStorageDefStore.SaveOrphanItem(id, item);
                storage.LoseItem(item, false);
                orphans++;
                dirty = true;
                continue;
            }

            // 本存档里已经有这门武学（只是 id 不同，比如上次在别的存档里被重排过）
            // → 直接把书指回已有 id，不再造副本，避免两个存档来回切换越堆越多
            var existingId = FindSameSkillId(dict, def);
            if (existingId > 0 && existingId != id)
            {
                book.skillID = existingId;
                remapped++;
                dirty = true;
                continue;
            }

            if (current == null)
            {
                // id 空闲：沿用原 id 注入，书一个字都不用改
                def.skillData.skillID = id;
                dict[id] = def;
                injected++;
                continue;
            }

            // id 被别的武学占了：换新 id
            if (!remap.TryGetValue(id, out var newId))
            {
                def.skillData.skillID = 0;
                newId = wd.AddCustomSkill(def);
                if (newId < 0)
                {
                    ExternalStorageDefStore.WriteOrphan(id, item.name);
                    ExternalStorageDefStore.SaveOrphanItem(id, item);
                    storage.LoseItem(item, false);
                    orphans++;
                    dirty = true;
                    continue;
                }

                remap[id] = newId;
                ExternalStorageDefStore.Save(newId, def);   // 让这本书下次进来能稳定命中
            }

            book.skillID = newId;
            remapped++;
            dirty = true;
        }

        if (dirty)
        {
            GameDataController.Instance?.SaveExternalStorageData();
        }

        Plugin.LOG.Msg($"[LYMod] 藏宝阁对账（{reason}）: 共 {total} 件" +
                       $"（书 {books}、自创 {customs}）；注入 {injected}、换 id {remapped}、清理 {orphans}");
    }

    /// <summary>判断两份定义是不是同一门武学（id 会变，靠名字 + 品质 + 类型认）</summary>
    private static bool SameSkill(CustomSkillData a, CustomSkillData b)
    {
        if (a?.skillData == null || b?.skillData == null) return false;
        return a.skillData.name == b.skillData.name
               && a.skillData.rareLv == b.skillData.rareLv
               && a.skillData.type == b.skillData.type;
    }

    /// <summary>在当前存档里找同名的自创武学，找不到返回 -1</summary>
    private static int FindSameSkillId(Il2CppSystem.Collections.Generic.Dictionary<int, CustomSkillData> dict,
        CustomSkillData def)
    {
        try
        {
            foreach (var kv in dict)
            {
                if (SameSkill(kv.Value, def)) return kv.Key;
            }
        }
        catch (Exception ex)
        {
            Plugin.LOG.Warning("[LYMod] 查找同名武学失败: " + ex.Message);
        }

        return -1;
    }

    /// <summary>按书名在当前存档的自创武学里反查 id（书上的 name 就是武学名，允许带后缀）</summary>
    private static int FindSameSkillIdByName(Il2CppSystem.Collections.Generic.Dictionary<int, CustomSkillData> dict,
        string name)
    {
        if (string.IsNullOrEmpty(name)) return -1;

        try
        {
            foreach (var kv in dict)
            {
                var skillName = kv.Value?.skillData?.name;
                if (string.IsNullOrEmpty(skillName)) continue;

                if (skillName == name || name.Contains(skillName) || skillName.Contains(name))
                {
                    return kv.Key;
                }
            }
        }
        catch (Exception ex)
        {
            Plugin.LOG.Warning("[LYMod] 按名字查找武学失败: " + ex.Message);
        }

        return -1;
    }
}
