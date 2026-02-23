using UnityEngine;
using System;

public static class Config 
{
    public static string DASHSCOPE_API_KEY 
    { 
        get 
        { 
            string key = Environment.GetEnvironmentVariable("DASHSCOPE_API_KEY");
            if (string.IsNullOrEmpty(key))
            {
                Debug.LogError("❌ 错误：未找到系统环境变量 DASHSCOPE_API_KEY");
            }
            return key;
        } 
    }
    
    // 模型名称
    public const string AUDIO_MODEL = "qwen-audio-turbo-latest";
    public const string IMAGE_MODEL = "wanx-v1";
    
    // ✅ 正确的 API 端点
    public const string AUDIO_API_URL = "https://dashscope.aliyuncs.com/api/v1/services/aigc/multimodal-generation/generation";
    public const string IMAGE_API_URL = "https://dashscope.aliyuncs.com/api/v1/services/aigc/text2image/image-synthesis";
    public const string TASK_API_URL = "https://dashscope.aliyuncs.com/api/v1/tasks/";
}
