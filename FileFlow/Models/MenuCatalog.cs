namespace FileFlow.Models;

/// <summary>
/// 右键菜单可配置项目录：集中定义每个菜单项的 key（持久化用）与中文标签（设置窗口显示用）。
/// 设置窗口据此渲染勾选列表，菜单构建据此判断某项是否被用户隐藏。
/// </summary>
public static class MenuCatalog
{
    public sealed record ItemDef(string Key, string Label, string Group);

    /// <summary>文件 / 文件夹右键菜单的全部可配置项。</summary>
    public static readonly ItemDef[] FileItems =
    {
        new("open", "打开", "顶部按钮"),
        new("copy", "复制", "顶部按钮"),
        new("cut", "剪切", "顶部按钮"),
        new("rename", "重命名", "顶部按钮"),
        new("delete", "删除", "顶部按钮"),
        new("openwith", "打开方式…", "文件"),
        new("opennewwindow", "在新窗口中打开", "文件"),
        new("copyto", "复制到…", "文件"),
        new("moveto", "移动到…", "文件"),
        new("copypath", "复制路径", "文件"),
        new("pin", "置顶 / 置底", "文件"),
        new("batchrename", "批量重命名", "文件"),
        new("vault", "移入私密空间", "文件"),
        new("folderlock", "锁定 / 解锁文件夹", "文件"),
        new("compress", "压缩为 ZIP", "压缩 / 解压"),
        new("extract", "解压到当前文件夹", "压缩 / 解压"),
        new("properties", "属性", "其他"),
        new("metadata", "编辑元数据…", "其他"),
    };

    /// <summary>空白处右键菜单的全部可配置项。</summary>
    public static readonly ItemDef[] EmptyItems =
    {
        new("newbtn", "新建（按钮）", "顶部按钮"),
        new("paste", "粘贴", "常用"),
        new("refresh", "刷新", "常用"),
        new("newfolder", "新建文件夹", "常用"),
        new("newtext", "新建文件（按系统注册类型）", "常用"),
        new("undo", "撤销", "常用"),
        new("selectall", "全选", "选择"),
        new("invert", "反向选择", "选择"),
        new("extractall", "解压全部", "压缩 / 解压"),
        new("favorite", "收藏", "其他"),
        new("reveal", "在资源管理器中显示", "其他"),
        new("properties", "属性", "其他"),
    };
}
