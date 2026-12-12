using CommunityToolkit.Mvvm.ComponentModel;
using System.Collections.Generic;
using RimTransAI.Loading;

namespace RimTransAI.Models;

public partial class TranslationItem : ObservableObject
{
    // XML中的键值，例如 "Gun_Revolver.label"
    [ObservableProperty] 
    private string _key = string.Empty;

    // 英文原文
    [ObservableProperty] 
    private string _originalText = string.Empty;

    // 当前状态 (例如: 等待中, 翻译中, 已完成)
    [ObservableProperty]
    private string _status = "等待中";

    // 从外部表格删除的字段仍保留内部结构信息，保存时用于清理旧 XML 节点或文件。
    [ObservableProperty]
    private bool _isExcluded;

    // 翻译后的中文
    [ObservableProperty] 
    private string _translatedText = string.Empty;

    // 注意：以下属性不使用 ObservableProperty，因为它们在初始化后不会改变，不需要 UI 绑定通知

    // Def 类型 (例如 "ThingDef", "RecipeDef")
    public string DefType { get; set; } = string.Empty;

    // 所属版本 (例如 "1.4", "1.5", 空字符串表示根目录/通用版本)
    public string Version { get; set; } = string.Empty;

    // 界面展示值：空版本表示跨版本通用的条目（如根目录 Languages/Keyed）。
    public string VersionDisplay => string.IsNullOrEmpty(Version) ? "通用" : Version;

    // 来源文件路径 (用于最后生成文件时确定输出位置)
    public string FilePath { get; set; } = string.Empty;

    // 提取原因代码（例如 Defs.ReflectionField / Keyed.Leaf）
    public string ExtractionReasonCode { get; set; } = string.Empty;

    // 提取上下文（例如 DefName/Path/Type）
    public string ExtractionSourceContext { get; set; } = string.Empty;

    // 是否为整体列表翻译（标记了 [TranslationCanChangeCount] 的字段）
    // 如果为 true，OriginalText 包含多个列表项（换行分隔），生成时使用 <li> 格式
    public bool IsListReplacement { get; set; } = false;

    // 五类多报标记（conditional / unknown_field / from_unused_version_folder / conflict_loser / patch_may_add）。
    // 用于 Excel 筛选与统计；空列表表示无标记。
    public List<string> Markers { get; init; } = [];

    /// <summary>标记的展示形式（空字符串表示无标记）。</summary>
    public string MarkerText => Markers.Count == 0 ? string.Empty : string.Join(", ", Markers);

    // §2.2 结构绑定（可空）：旧缓存缺失时为空，写回前须走 WriteProjection.BindLegacy 唯一定位，
    // 不允许从展示文本按换行重建整表。
    public TranslationBinding? Binding { get; init; }

    // §2.2 结构化译文值（可空）：区分标量/列表项/整表/SlateRef 等。
    public TranslationValue? Value { get; init; }
}
