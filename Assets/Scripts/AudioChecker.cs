// 临时测试脚本
using UnityEngine;
using System.IO;

public class AudioChecker : MonoBehaviour
{
    public string audioPath;
    
    void Start()
    {
        if (!File.Exists(audioPath))
        {
            Debug.LogError($"❌ 文件不存在：{audioPath}");
            return;
        }
        
        long size = new FileInfo(audioPath).Length;
        Debug.Log($"✅ 文件存在，大小：{size / 1024} KB");
        
        if (size > 2 * 1024 * 1024)
            Debug.LogWarning("⚠️ 文件超过 2MB，建议压缩");
    }
}
