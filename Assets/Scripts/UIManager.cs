using UnityEngine;
using UnityEngine.UI;
using TMPro; // ⚠️ 添加这个命名空间
using System.Threading.Tasks;

public class UIManager : MonoBehaviour
{
    [Header("UI 组件")]
    public Button generateButton;
    public RawImage displayImage;
    public TMP_Text statusText; // ⚠️ 改为 TMP_Text

    [Header("测试配置")]
    // 在这里填入你电脑上的音频绝对路径
    public string testAudioPath = ""; 

    void Start()
    {
        if (generateButton != null)
            generateButton.onClick.AddListener(OnGenerateClick);
        
        UpdateStatus("就绪");
    }

    async void OnGenerateClick()
    {
        if (string.IsNullOrEmpty(testAudioPath))
        {
            UpdateStatus("X 请在 Inspector 中设置测试音频路径！");
            return;
        }

        if (!System.IO.File.Exists(testAudioPath))
        {
            UpdateStatus($"X 文件不存在：{testAudioPath}");
            return;
        }

        // 锁定按钮防止重复点击
        SetInteractable(false);
        UpdateStatus("正在处理...");

        // 调用 AI 客户端
        Texture2D tex = await DashScopeClient.Instance.GeneratePatternFromAudio(testAudioPath);

        if (tex != null)
        {
            displayImage.texture = tex;
            UpdateStatus("OK 生成成功！");
        }
        else
        {
            UpdateStatus("X 生成失败，请查看 Console");
        }

        SetInteractable(true);
    }

    void UpdateStatus(string msg)
    {
        if (statusText != null) 
            statusText.text = msg;
        Debug.Log($"[状态] {msg}");
    }

    void SetInteractable(bool value)
    {
        if (generateButton != null) 
            generateButton.interactable = value;
    }
}
