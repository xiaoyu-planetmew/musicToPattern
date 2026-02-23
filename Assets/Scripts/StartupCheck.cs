using UnityEngine;

public class StartupCheck : MonoBehaviour
{
    void Start()
    {
        string key = Config.DASHSCOPE_API_KEY;
        if (string.IsNullOrEmpty(key))
        {
            Debug.LogError("⚠️ 致命错误：无法读取 DASHSCOPE_API_KEY 环境变量！");
            Debug.LogError("⚠️ 请检查系统设置并重启 Unity。");
        }
        else
        {
            Debug.Log($"✅ 系统检查通过：API Key 已加载 ({key.Substring(0, 5)}...)");
        }
    }
}
