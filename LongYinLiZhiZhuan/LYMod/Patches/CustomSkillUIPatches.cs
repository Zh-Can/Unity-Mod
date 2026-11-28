using System;
using System.Collections;
using HarmonyLib;
using Il2Cpp;
using MelonLoader;
using UnityEngine;
using UnityEngine.UI;

namespace LYMod.Patches;

// 自创武功界面：特性（特效）列表选多了会溢出白色框体，且无法滚动。
//
// 实际 prefab 层级（从 level3 资源里读出的真实数据）：
//   Canvas/CustomSkillCreateUI/CustomSkillCreateRoot/SpeAddDataUI   (RectTransform 100x100，仅占位)
//     ├── Back                     220x250 @ (0,-250)   ← 白色框体，这才是可见区域
//     ├── ChooseNewSpeAddDataButton 200x40 @ (0,-100)   ← "新增特效" 按钮，在框外上方
//     └── SpeAddDataGrid           100x100 @ (0,-250)   ← 特效条目容器，sizeDelta 无意义
//
// 注意：grid 的 100x100 是占位值，不是显示区域；照抄它会把内容裁成一个 100x100 的小方块。
//
// 改造方式（三层，标准 uGUI ScrollRect 结构）：
//   SpeAddDataUI
//     ├── Back                      原样不动
//     ├── ChooseNewSpeAddDataButton 原样不动
//     └── LYModSpeAddViewport       220x250 @ (0,-250)，Image(透明) + RectMask2D + ScrollRect
//           └── LYModSpeAddContent  锚点/轴心在顶部，高度按内容算
//                 └── SpeAddDataGrid  只调锚点/轴心/位置，尺寸与子项一律不动
//
// 条目（Text / 删除按钮）及其内部布局全程不碰，所以不会再出现文字被截、按钮出框。
public class CustomSkillUIPatches
{
    private const string ViewportName = "LYModSpeAddViewport";
    private const string ContentName = "LYModSpeAddContent";

    private static bool _loggedSetup;
    private static bool _loggedGrow;
    private static bool _loggedDiag;
    private static bool _loggedCount;
    private static bool _recalcQueued;

    [HarmonyPostfix]
    [HarmonyPatch(typeof(CustomSkillCreateController), nameof(CustomSkillCreateController.ShowCreatePanel))]
    public static void ShowCreatePanel_Postfix(CustomSkillCreateController __instance)
    {
        _loggedDiag = false;    // 每次开面板重新打一份诊断
        _loggedCount = false;
        Setup(__instance, "ShowCreatePanel", true);
    }

    [HarmonyPostfix]
    [HarmonyPatch(typeof(CustomSkillCreateController), nameof(CustomSkillCreateController.RefreshSpeAddDataGrid))]
    public static void RefreshSpeAddDataGrid_Postfix(CustomSkillCreateController __instance)
        => Setup(__instance, "RefreshSpeAddDataGrid", false);

    [HarmonyPostfix]
    [HarmonyPatch(typeof(CustomSkillCreateController), nameof(CustomSkillCreateController.ChooseSpeAddData))]
    public static void ChooseSpeAddData_Postfix(CustomSkillCreateController __instance)
        => Setup(__instance, "ChooseSpeAddData", false);

    private static void Setup(CustomSkillCreateController controller, string from, bool queueRecalc)
    {
        try
        {
            if (controller == null) return;
            if (!Plugin.Instance.SpeAddScrollFlag.Value) return;

            var grid = controller.speAddDataGrid;
            if (grid == null) return;

            var gridRt = grid.transform.TryCast<RectTransform>();
            if (gridRt == null) return;

            var contentRt = gridRt.parent;
            if (contentRt == null) return;

            // 已经改造过：content 的父级是视口
            if (contentRt.name == ContentName && contentRt.parent != null && contentRt.parent.name == ViewportName)
            {
                var vpRt = contentRt.parent.TryCast<RectTransform>();
                if (vpRt != null)
                {
                    var crt = contentRt.TryCast<RectTransform>();
                    ApplyLayout(gridRt, crt, vpRt, from);
                    QueueRecalc(gridRt, crt, vpRt);   // 条目可能还在生成，跟随一小段时间
                }

                LogCount(controller, gridRt, from);
                return;
            }

            var hostRt = contentRt.TryCast<RectTransform>();
            if (hostRt == null) return;

            BuildViewport(gridRt, hostRt, from);
            LogCount(controller, gridRt, from);

            {
                var c = gridRt.parent.TryCast<RectTransform>();
                var v = c != null ? c.parent.TryCast<RectTransform>() : null;
                if (c != null && v != null) QueueRecalc(gridRt, c, v);
            }
        }
        catch (Exception ex)
        {
            Plugin.LOG.Warning($"[LYMod][SpeAdd][{from}] 处理失败: {ex}");
        }
    }

    private static void LogCount(CustomSkillCreateController controller, RectTransform gridRt, string from)
    {
        if (_loggedCount) return;
        _loggedCount = true;

        var n = -1;
        try
        {
            n = controller.GetSpeAddDataCount();
        }
        catch
        {
            // 忽略：只是诊断
        }

        var active = 0;
        for (var i = 0; i < gridRt.childCount; i++)
        {
            var c = gridRt.GetChild(i);
            if (c != null && c.gameObject.activeSelf) active++;
        }

        Plugin.LOG.Msg($"[LYMod][SpeAdd] 数量核对（{from}）：GetSpeAddDataCount={n}，" +
                       $"grid 子物体={gridRt.childCount}，激活={active}");
    }

    private static void BuildViewport(RectTransform gridRt, RectTransform host, string from)
    {
        // 白色框体 Back 才是真实可见区域；拿不到就退回 220x250
        var backRt = host.Find("Back")?.TryCast<RectTransform>();
        var boxSize = new Vector2(220f, 250f);
        var boxPos = new Vector2(0f, -250f);
        var boxAnchorMin = new Vector2(0.5f, 0.5f);
        var boxAnchorMax = new Vector2(0.5f, 0.5f);

        if (backRt != null)
        {
            var s = backRt.sizeDelta;
            if (s.x > 60f && s.y > 60f)
            {
                boxSize = s;
                boxPos = backRt.anchoredPosition;
                boxAnchorMin = backRt.anchorMin;
                boxAnchorMax = backRt.anchorMax;
            }
        }

        var gridSize = gridRt.sizeDelta;
        var gridSibling = gridRt.GetSiblingIndex();

        // 视口
        var vpGo = new GameObject(ViewportName);
        var vpRt = vpGo.AddComponent<RectTransform>();
        vpRt.SetParent(host, false);
        vpRt.SetSiblingIndex(gridSibling);
        vpRt.anchorMin = boxAnchorMin;
        vpRt.anchorMax = boxAnchorMax;
        vpRt.pivot = new Vector2(0.5f, 0.5f);
        vpRt.anchoredPosition = boxPos;
        vpRt.sizeDelta = boxSize;
        vpRt.localScale = Vector3.one;

        var img = vpGo.AddComponent<Image>();
        img.color = new Color(0f, 0f, 0f, 0f);
        img.raycastTarget = true;
        vpGo.AddComponent<RectMask2D>();

        // content（顶部对齐、轴心在顶边，高度稍后按内容算）
        var contentGo = new GameObject(ContentName);
        var contentRt = contentGo.AddComponent<RectTransform>();
        contentRt.SetParent(vpRt, false);
        contentRt.anchorMin = new Vector2(0.5f, 1f);
        contentRt.anchorMax = new Vector2(0.5f, 1f);
        contentRt.pivot = new Vector2(0.5f, 1f);
        contentRt.anchoredPosition = Vector2.zero;
        contentRt.sizeDelta = new Vector2(boxSize.x, boxSize.y);
        contentRt.localScale = Vector3.one;

        // grid 搬进 content：只改锚点/轴心/位置，尺寸和子项完全不动
        gridRt.SetParent(contentRt, false);
        gridRt.anchorMin = new Vector2(0.5f, 1f);
        gridRt.anchorMax = new Vector2(0.5f, 1f);
        gridRt.pivot = new Vector2(0.5f, 0.5f);
        gridRt.anchoredPosition = new Vector2(0f, -boxSize.y * 0.5f);
        gridRt.sizeDelta = gridSize;
        gridRt.localScale = Vector3.one;

        var scroll = vpGo.AddComponent<ScrollRect>();
        scroll.viewport = vpRt;
        scroll.content = contentRt;
        scroll.horizontal = false;
        scroll.vertical = true;
        scroll.movementType = ScrollRect.MovementType.Clamped;
        scroll.scrollSensitivity = 30f;
        scroll.inertia = true;
        scroll.decelerationRate = 0.135f;

        ApplyLayout(gridRt, contentRt, vpRt, from);

        scroll.verticalNormalizedPosition = 1f;   // 从顶部开始

        if (!_loggedSetup)
        {
            _loggedSetup = true;
            Plugin.LOG.Msg($"[LYMod][SpeAdd] 滚动区已建立（{from}）：视口 {boxSize.x:0}x{boxSize.y:0} @ {boxPos}，" +
                           $"条目 {gridRt.childCount}，内容高 {contentRt.sizeDelta.y:0}" +
                           (backRt == null ? "（Back 未找到，用默认值）" : ""));
        }
    }

    /// <summary>
    /// 按条目实际范围重算视口宽度、content 高度，并把 grid 摆到"顶部留白 + 内容"的位置。
    /// 只改视口/content 的尺寸和 grid 的位置，条目内部的尺寸/文字/按钮完全不动。
    /// </summary>
    private static void ApplyLayout(RectTransform gridRt, RectTransform contentRt, RectTransform vpRt, string from)
    {
        if (contentRt == null || vpRt == null) return;

        // 防御：如果外部代码改过锚点/轴心，内容会被"居中"，表现就是首尾各切一半
        var topAnchor = new Vector2(0.5f, 1f);
        if (!Near(contentRt.anchorMin, topAnchor)) contentRt.anchorMin = topAnchor;
        if (!Near(contentRt.anchorMax, topAnchor)) contentRt.anchorMax = topAnchor;
        if (!Near(contentRt.pivot, topAnchor)) contentRt.pivot = topAnchor;
        if (!Near(gridRt.anchorMin, topAnchor)) gridRt.anchorMin = topAnchor;
        if (!Near(gridRt.anchorMax, topAnchor)) gridRt.anchorMax = topAnchor;
        if (!Near(gridRt.pivot, new Vector2(0.5f, 0.5f))) gridRt.pivot = new Vector2(0.5f, 0.5f);

        var vh = vpRt.rect.height;
        if (vh <= 1f) return;

        // 白色框体只作为"最小宽度"，真实宽度取条目范围（删除按钮本来就超出框体）
        var host = vpRt.parent;
        var backRt = host != null ? host.Find("Back")?.TryCast<RectTransform>() : null;
        var baseW = backRt != null ? backRt.sizeDelta.x : 220f;
        if (baseW < 60f) baseW = 220f;

        float top, bottom, left, right;
        var hasItems = TryMeasure(gridRt, out top, out bottom, out left, out right);

        // 中心保持不动，左右都要罩住（删除按钮通常在右侧，超出白框）
        var margin = 12f;
        var width = hasItems
            ? Mathf.Max(baseW, 2f * Mathf.Max(Mathf.Abs(left), Mathf.Abs(right)) + margin)
            : baseW;

        float gridY;
        float height;

        if (!hasItems)
        {
            gridY = -vh * 0.5f;
            height = vh;
        }
        else
        {
            // 放得下就居中；放不下（或贴边）就上下各留 6px 并允许滚动
            var span = top - bottom;
            var pad = Mathf.Max(6f, (vh - span) * 0.5f);
            gridY = -pad - top;
            height = Mathf.Max(vh, span + pad * 2f);
        }

        // 滚动条位置：撑高前先记住"是不是停在顶部"。
        // 内容高度 == 视口高度时归一化位置没有意义（可能是 NaN / 中间值），
        // 撑高后若不重置，就会停在中间 —— 表现为首项上半截、末项下半截被裁掉。
        var scroll = vpRt.GetComponent<ScrollRect>();
        var atTop = true;
        if (scroll != null && scroll.content != null)
        {
            atTop = scroll.content.anchoredPosition.y > -0.5f;
            var norm = scroll.verticalNormalizedPosition;
            if (float.IsNaN(norm) || float.IsInfinity(norm) || norm <= 0.001f || norm >= 0.999f)
            {
                atTop = true;
            }
        }

        // 宽度
        var vpSize = vpRt.sizeDelta;
        if (Mathf.Abs(vpSize.x - width) > 0.5f)
        {
            vpRt.sizeDelta = new Vector2(width, vpSize.y);
        }

        // 位置固定为 x=0（grid 原本就在框体水平中心）
        gridRt.anchoredPosition = new Vector2(0f, gridY);

        // 高度
        var cSize = contentRt.sizeDelta;
        var heightChanged = Mathf.Abs(cSize.y - height) > 0.5f || Mathf.Abs(cSize.x - width) > 0.5f;
        if (heightChanged)
        {
            contentRt.sizeDelta = new Vector2(width, height);
            LayoutRebuilder.ForceRebuildLayoutImmediate(contentRt);
        }

        if (scroll != null)
        {
            if (atTop)
            {
                // 直接钉到顶部：归一化值在内容高度变化时可能取到中间值，
                // 而 ScrollRect 内部缓存的起始位置也可能是旧的，所以最后再写一次坐标。
                scroll.verticalNormalizedPosition = 1f;
                contentRt.anchoredPosition = new Vector2(contentRt.anchoredPosition.x, 0f);
            }
            else if (heightChanged)
            {
                var norm = scroll.verticalNormalizedPosition;
                if (float.IsNaN(norm) || float.IsInfinity(norm)) norm = 1f;
                scroll.verticalNormalizedPosition = Mathf.Clamp01(norm);
            }
        }

        if (!_loggedGrow && hasItems && height > vh + 0.5f)
        {
            _loggedGrow = true;
            Plugin.LOG.Msg($"[LYMod][SpeAdd] 内容撑高（{from}）：条目 {gridRt.childCount}，" +
                           $"视口 {width:0}x{vh:0}，内容 {height:0}，可滚 {height - vh:0}");
        }

        if (!_loggedDiag && hasItems)
        {
            _loggedDiag = true;
            var sb = new System.Text.StringBuilder();
            for (var i = 0; i < gridRt.childCount; i++)
            {
                var c = gridRt.GetChild(i).TryCast<RectTransform>();
                if (c == null) continue;
                sb.Append($"[{i} {c.name} act={c.gameObject.activeSelf} " +
                          $"size={c.rect.width:0}x{c.rect.height:0} pos=({c.localPosition.x:0},{c.localPosition.y:0})]");
            }

            Plugin.LOG.Msg($"[LYMod][SpeAdd] 条目诊断：childCount={gridRt.childCount}，跨度 {top - bottom:0}，" +
                           $"视口高 {vh:0}，内容高 {height:0}，视口宽 {width:0}；{sb}");
        }
    }

    private static bool Near(Vector2 a, Vector2 b) => (a - b).sqrMagnitude < 0.0001f;

    private static bool TryMeasure(RectTransform gridRt, out float top, out float bottom, out float left, out float right)
    {
        top = float.MinValue;
        bottom = float.MaxValue;
        left = float.MaxValue;
        right = float.MinValue;
        var any = false;

        for (var i = 0; i < gridRt.childCount; i++)
        {
            var c = gridRt.GetChild(i).TryCast<RectTransform>();
            if (c == null || !c.gameObject.activeSelf) continue;

            // 必须量整棵子树：删除按钮是条目的子物体，本身就在条目矩形之外
            float t, b, l, r;
            if (!TryMeasureSubtree(gridRt, c, out t, out b, out l, out r)) continue;

            top = Mathf.Max(top, t);
            bottom = Mathf.Min(bottom, b);
            left = Mathf.Min(left, l);
            right = Mathf.Max(right, r);
            any = true;
        }

        if (!any || top <= bottom)
        {
            top = 0f;
            bottom = 0f;
            left = 0f;
            right = 0f;
            return false;
        }

        return true;
    }

    private static bool TryMeasureSubtree(RectTransform root, RectTransform child, out float top, out float bottom, out float left, out float right)
    {
        top = bottom = left = right = 0f;

        try
        {
            var bounds = RectTransformUtility.CalculateRelativeRectTransformBounds(root, child);
            top = bounds.max.y;
            bottom = bounds.min.y;
            left = bounds.min.x;
            right = bounds.max.x;
            return top > bottom;
        }
        catch
        {
            // 退路：只量条目自身矩形
            var r = child.rect;
            var p = child.localPosition;
            var sy = Mathf.Abs(child.localScale.y);
            if (sy <= 0.001f) sy = 1f;
            var sx = Mathf.Abs(child.localScale.x);
            if (sx <= 0.001f) sx = 1f;

            top = p.y + r.yMax * sy;
            bottom = p.y + r.yMin * sy;
            left = p.x + r.xMin * sx;
            right = p.x + r.xMax * sx;
            return top > bottom;
        }
    }

    /// <summary>
    /// 条目是面板打开后才实例化的，且可能分几帧才摆好位置。
    /// 这里在布局后跟随一小段时间：签名一变化就重算，连续 6 帧不变就停（不常驻轮询）。
    /// </summary>
    private static void QueueRecalc(RectTransform gridRt, RectTransform contentRt, RectTransform vpRt)
    {
        if (_recalcQueued) return;
        _recalcQueued = true;
        MelonCoroutines.Start(WatchLayout(gridRt, contentRt, vpRt));
    }

    private static IEnumerator WatchLayout(RectTransform gridRt, RectTransform contentRt, RectTransform vpRt)
    {
        var lastSig = string.Empty;
        var stable = 0;

        for (var frame = 0; frame < 180; frame++)
        {
            yield return null;

            if (gridRt == null || contentRt == null || vpRt == null) break;

            var sig = Signature(gridRt);
            if (sig != lastSig)
            {
                lastSig = sig;
                stable = 0;
                ApplyLayout(gridRt, contentRt, vpRt, "跟随刷新");
            }
            else if (++stable >= 6)
            {
                break;
            }
        }

        _recalcQueued = false;
    }

    /// <summary>条目数量 + 各自位置/尺寸的指纹，用来判断"布局有没有变"。</summary>
    private static string Signature(RectTransform gridRt)
    {
        var sb = new System.Text.StringBuilder(64);
        sb.Append(gridRt.childCount).Append('|');
        for (var i = 0; i < gridRt.childCount; i++)
        {
            var c = gridRt.GetChild(i).TryCast<RectTransform>();
            if (c == null) continue;
            sb.Append(c.gameObject.activeSelf ? '1' : '0')
              .Append((int)Mathf.Round(c.localPosition.y)).Append(',')
              .Append((int)Mathf.Round(c.rect.height)).Append(';');
        }

        return sb.ToString();
    }
}
