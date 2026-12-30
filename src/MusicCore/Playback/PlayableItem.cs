namespace MusicCore.Playback;

/// <summary>一条待播条目：文件路径 + 已算好的音量归一化系数。</summary>
/// <param name="Gain">线性增益系数，1 表示不做处理。</param>
public sealed record PlayableItem(string Path, float Gain = 1f);
