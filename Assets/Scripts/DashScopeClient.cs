using System;
using System.Threading.Tasks;
using UnityEngine;
using UnityEngine.Networking;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using System.IO;
using System.Text;

public class DashScopeClient : MonoBehaviour
{
    public static DashScopeClient Instance;

    private void Awake()
    {
        if (Instance == null) Instance = this;
        else Destroy(gameObject);
    }

    public async Task<Texture2D> GeneratePatternFromAudio(string audioPath)
    {
        try
        {
            Debug.Log($"[1/5] 正在读取音频：{audioPath}");
            
            if (!File.Exists(audioPath))
            {
                Debug.LogError($"文件不存在：{audioPath}");
                return null;
            }

            byte[] audioBytes = await Task.Run(() => File.ReadAllBytes(audioPath));
            Debug.Log($"[1/5] 音频大小：{audioBytes.Length / 1024} KB");

            // 限制大小 (< 10MB)
            if (audioBytes.Length > 10 * 1024 * 1024)
            {
                Debug.LogError("音频文件过大 (>10MB)，请压缩");
                return null;
            }

            string base64Audio = Convert.ToBase64String(audioBytes).Replace("\r", "").Replace("\n", "");
            string mimeType = GetMimeType(audioPath);
            
            Debug.Log($"[1/5] MIME 类型：{mimeType}");
            Debug.Log($"[1/5] Base64 长度：{base64Audio.Length} 字符");

            // 2. 调用音频分析 API（多模态端点）
            Debug.Log("[2/5] 正在分析音频特征...");
            string audioDescription = await AnalyzeAudioAsync(base64Audio, mimeType);
            
            // 备用方案：如果音频分析失败，使用默认描述
            if (string.IsNullOrEmpty(audioDescription)) 
            {
                Debug.LogWarning("⚠️ 音频分析失败，使用默认描述继续生成...");
                audioDescription = "现代电子音乐，节奏明快，科技感，未来风格，蓝色和紫色调，抽象几何图案";
            }

            Debug.Log($"[2/5] 分析结果：{audioDescription}");

            // 3. 构造生图 Prompt
            string imagePrompt = $"基于以下音乐特征创作一个无缝装饰纹样 (Seamless Pattern)：{audioDescription}。要求：抽象艺术风格，高分辨率，适合做纹理，不要文字，不要具体物体。";

            // 4. 调用文生图 API
            Debug.Log("[3/5] 正在生成纹样图像...");
            string imageUrl = await GenerateImageAsync(imagePrompt);
            if (string.IsNullOrEmpty(imageUrl)) 
            {
                Debug.LogError("图像生成失败");
                return null;
            }

            // 5. 下载图片
            Debug.Log("[4/5] 正在下载图像...");
            Texture2D texture = await DownloadTextureAsync(imageUrl);
            
            Debug.Log("[5/5] 完成！");
            return texture;
        }
        catch (Exception e)
        {
            Debug.LogError($"生成流程失败：{e.Message}");
            Debug.LogError($"堆栈：{e.StackTrace}");
            return null;
        }
    }

    private string GetMimeType(string path)
    {
        string ext = Path.GetExtension(path).ToLower();
        switch (ext)
        {
            case ".mp3": return "audio/mpeg";
            case ".wav": return "audio/wav";
            case ".m4a": return "audio/mp4";
            default: return "audio/wav";
        }
    }

    // 音频分析 API（多模态端点）
    // 音频分析 API（OpenAI 兼容格式）
private async Task<string> AnalyzeAudioAsync(string base64Audio, string mimeType)
{
    if (string.IsNullOrEmpty(Config.DASHSCOPE_API_KEY))
    {
        Debug.LogError("API Key 缺失");
        return null;
    }

    // OpenAI 兼容格式的请求体
    var payload = new
    {
        model = Config.AUDIO_MODEL,
        messages = new[]
        {
            new
            {
                role = "user",
                content = new object[]
                {
                    new { type = "audio_url", audio_url = new { url = $"data:{mimeType};base64,{base64Audio}" } },
                    new { type = "text", text = "请分析这段音频的时代背景、音调高低、音乐风格、情绪色彩。请用简洁的关键词回答，用逗号分隔。" }
                }
            }
        },
        max_tokens = 500
    };

    string json = JsonConvert.SerializeObject(payload);
    Debug.Log($"[音频分析] 请求端点：{Config.AUDIO_API_URL}");
    Debug.Log($"[音频分析] 请求模型：{Config.AUDIO_MODEL}");
    Debug.Log($"[音频分析] 请求体大小：{json.Length / 1024} KB");

    try
    {
        string response = await SendPostRequestAsync(Config.AUDIO_API_URL, json, false);
        Debug.Log($"[音频分析] API 响应：{response}");

        JObject jsonResponse = JObject.Parse(response);
        
        // 检查错误
        if (jsonResponse["error"] != null)
        {
            string errorCode = jsonResponse["error"]["code"]?.ToString() ?? "未知错误";
            string errorMsg = jsonResponse["error"]["message"]?.ToString() ?? "未知错误";
            Debug.LogError($"音频分析 API 错误 [{errorCode}]: {errorMsg}");
            return null;
        }

        // OpenAI 格式：choices[0].message.content
        return jsonResponse["choices"][0]["message"]["content"].ToString();
    }
    catch (Exception e)
    {
        Debug.LogError($"音频分析请求失败：{e.Message}");
        return null;
    }
}


    // 文生图 API（异步任务模式）
    private async Task<string> GenerateImageAsync(string prompt)
    {
        var payload = new
        {
            model = Config.IMAGE_MODEL,
            input = new { prompt = prompt },
            parameters = new 
            { 
                style = "<auto>", 
                size = "1024*1024",
                n = 1
            }
        };

        string json = JsonConvert.SerializeObject(payload);
        Debug.Log($"[生图] 请求端点：{Config.IMAGE_API_URL}");
        Debug.Log($"[生图] 请求模型：{Config.IMAGE_MODEL}");
        Debug.Log($"[生图] Prompt: {prompt.Substring(0, Math.Min(50, prompt.Length))}...");
        
        // ⚠️ 关键：启用异步调用
        string response = await SendPostRequestAsync(Config.IMAGE_API_URL, json, true);

        Debug.Log($"[生图] API 响应：{response}");

        JObject jsonResponse = JObject.Parse(response);

        // 检查错误
        if (jsonResponse["code"] != null)
        {
            string errorCode = jsonResponse["code"].ToString();
            string errorMsg = jsonResponse["message"]?.ToString() ?? "未知错误";
            Debug.LogError($"生图 API 错误 [{errorCode}]: {errorMsg}");
            return null;
        }

        // 获取 task_id 并轮询
        if (jsonResponse["output"]["task_id"] != null)
        {
            string taskId = jsonResponse["output"]["task_id"].ToString();
            Debug.Log($"[生图] 任务 ID: {taskId}");
            Debug.Log($"[生图] 开始轮询任务状态...");
            return await PollTaskStatusAsync(taskId);
        }

        // 备用：直接返回结果
        if (jsonResponse["output"]["results"] != null)
        {
            try 
            {
                return jsonResponse["output"]["results"][0]["url"].ToString();
            } 
            catch { }
        }

        Debug.LogError($"生图 API 返回未知格式：{response}");
        return null;
    }

    // 轮询任务状态
    private async Task<string> PollTaskStatusAsync(string taskId)
    {
        int maxRetries = 60;  // 最多等待 2 分钟
        int retryCount = 0;

        Debug.Log($"[轮询] 开始轮询任务：{taskId}");

        while (retryCount < maxRetries)
        {
            await Task.Delay(2000);  // 每 2 秒查询一次
            retryCount++;
            Debug.Log($"[轮询] 第 {retryCount}/{maxRetries} 次...");

            using (UnityWebRequest www = UnityWebRequest.Get($"{Config.TASK_API_URL}{taskId}"))
            {
                www.SetRequestHeader("Authorization", $"Bearer {Config.DASHSCOPE_API_KEY}");
                await www.SendWebRequest();

                if (www.result == UnityWebRequest.Result.Success)
                {
                    string responseText = www.downloadHandler.text;
                    Debug.Log($"[轮询] 响应：{responseText}");

                    JObject taskResponse = JObject.Parse(responseText);
                    string status = taskResponse["output"]["task_status"].ToString();

                    Debug.Log($"[轮询] 任务状态：{status}");

                    if (status == "SUCCEEDED")
                    {
                        Debug.Log($"[轮询] 任务成功！");
                        return taskResponse["output"]["results"][0]["url"].ToString();
                    }
                    else if (status == "FAILED")
                    {
                        string errorMsg = taskResponse["output"]["message"]?.ToString() ?? "任务失败";
                        Debug.LogError($"[轮询] 任务失败：{errorMsg}");
                        return null;
                    }
                    // PENDING 或 RUNNING 继续循环
                }
                else
                {
                    Debug.LogError($"[轮询] HTTP 错误：{www.error}");
                }
            }
        }
        
        Debug.LogError($"[轮询] 任务超时（{maxRetries * 2}秒）");
        return null;
    }

    // 下载纹理
    private async Task<Texture2D> DownloadTextureAsync(string url)
    {
        using (UnityWebRequest www = UnityWebRequestTexture.GetTexture(url))
        {
            await www.SendWebRequest();
            if (www.result == UnityWebRequest.Result.Success)
            {
                return DownloadHandlerTexture.GetContent(www);
            }
            else
            {
                Debug.LogError(www.error);
                return null;
            }
        }
    }

    // 通用 HTTP POST（支持异步模式）
    private async Task<string> SendPostRequestAsync(string url, string json, bool isAsync = false)
    {
        if (string.IsNullOrEmpty(Config.DASHSCOPE_API_KEY))
            throw new Exception("API Key 缺失");

        Debug.Log($"[HTTP] POST {url}");
        if (isAsync)
        {
            Debug.Log($"[HTTP] 模式：异步任务");
        }

        using (UnityWebRequest www = new UnityWebRequest(url, "POST"))
        {
            byte[] bodyRaw = Encoding.UTF8.GetBytes(json);
            www.uploadHandler = new UploadHandlerRaw(bodyRaw);
            www.downloadHandler = new DownloadHandlerBuffer();

            www.SetRequestHeader("Authorization", $"Bearer {Config.DASHSCOPE_API_KEY}");
            www.SetRequestHeader("Content-Type", "application/json");
            
            // ⚠️ 关键：异步调用头
            if (isAsync)
            {
                www.SetRequestHeader("X-DashScope-Async", "enable");
            }
            
            www.timeout = 120;

            await www.SendWebRequest();
            
            Debug.Log($"[HTTP] 状态码：{www.responseCode}");
            Debug.Log($"[HTTP] 响应：{www.downloadHandler.text}");

            if (www.result == UnityWebRequest.Result.Success)
            {
                return www.downloadHandler.text;
            }
            else
            {
                throw new Exception($"HTTP Error {www.responseCode}: {www.downloadHandler.text}");
            }
        }
    }
}
