// What the fence and the dialog say, in PecoFence's display language.

namespace PfMusic;

static class Words
{
    // English, 简体中文, 繁體中文.
    static readonly Dictionary<string, string[]> Table = new()
    {
        ["pick"] = ["Choose music folder…", "选择音乐文件夹…", "選擇音樂資料夾…"],
        ["title"] = ["Music player", "音乐播放器", "音樂播放器"],
        ["dialogTitle"] = ["Choose the music folder", "选择音乐文件夹", "選擇音樂資料夾"],
        ["noFolder"] = ["No music folder chosen yet", "还没有选音乐文件夹", "還沒有選音樂資料夾"],
        ["noMusic"] = ["No music in this folder", "这个文件夹里没有音乐", "這個資料夾裡沒有音樂"],
        ["unreadable"] = ["This folder cannot be read", "读不到这个文件夹", "讀不到這個資料夾"],
        ["reading"] = ["Reading the folder…", "正在读取文件夹…", "正在讀取資料夾…"],
        ["opening"] = ["Opening…", "正在打开…", "正在開啟…"],
        ["noPlayer"] = ["The player could not be started", "播放程序没有启动", "播放程式沒有啟動"],
        ["failed"] = ["Could not play, skipped:", "无法播放，已跳过：", "無法播放，已略過："],
        ["cut"] = ["A large folder: read in part", "文件夹较大，只读取了一部分", "資料夾較大，只讀取了一部分"],
        ["toggle"] = ["Play or pause", "播放 / 暂停", "播放 / 暫停"],
        ["play"] = ["Play", "播放", "播放"],
        ["pause"] = ["Pause", "暂停", "暫停"],
        ["playing"] = ["Playing", "播放中", "播放中"],
        ["paused"] = ["Paused", "已暂停", "已暫停"],
        ["hideTray"] = ["Hide the tray icon", "隐藏托盘图标", "隱藏託盤圖示"],
        ["showTray"] = ["Show the tray icon", "显示托盘图标", "顯示託盤圖示"],
        ["quit"] = ["Quit the player", "退出播放器", "退出播放器"],
        ["prev"] = ["Previous", "上一首", "上一首"],
        ["next"] = ["Next", "下一首", "下一首"],
        ["open"] = ["Open the folder", "打开文件夹", "開啟資料夾"],
        ["seek"] = ["Click or drag to move within the song", "点击或拖动以调整进度", "點擊或拖曳以調整進度"],
        ["settings"] = [
            "# PfMusic settings: after folder= comes the folder with the music (you may edit this by hand).",
            "# PfMusic 的设置：folder= 后面是放音乐的文件夹（可以手动修改）。",
            "# PfMusic 的設定：folder= 後面是放音樂的資料夾（可以手動修改）。"
        ],
    };
    static int index;

    public static void Set(string? language)
    {
        index = 0;
        if (language is null || !language.StartsWith("zh", StringComparison.OrdinalIgnoreCase)) return;
        index = language.Contains("TW", StringComparison.OrdinalIgnoreCase)
            || language.Contains("HK", StringComparison.OrdinalIgnoreCase)
            || language.Contains("Hant", StringComparison.OrdinalIgnoreCase) ? 2 : 1;
    }

    public static string Get(string key) => Table[key][index];
}
