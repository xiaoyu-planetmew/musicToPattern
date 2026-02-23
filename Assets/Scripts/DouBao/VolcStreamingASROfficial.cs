using UnityEngine;
using UnityEngine.UI;
using System;
using System.Text;
using System.IO;
using System.Threading.Tasks;
using System.Collections;
using System.Collections.Generic;
using Newtonsoft.Json;
using System.Buffers.Binary;
using NativeWebSocket;
// 核心补充：解决UnityWebRequest找不到的问题
using UnityEngine.Networking;

#region 数据模型（严格按火山引擎2025.12.01官方文档定义）
/// <summary>
/// 流式ASR服务端响应模型（官方标准）
/// </summary>
public class VolcASRResponse
{
    public AudioInfo audio_info { get; set; }
    public ASRResult result { get; set; }
}

public class AudioInfo
{
    public int duration { get; set; } // 音频时长(ms)
}

public class ASRResult
{
    public string text { get; set; } // 核心识别文本
    public List<ASRUtterance> utterances { get; set; } // 分句信息（可选）
}

public class ASRUtterance
{
    public bool definite { get; set; } // 是否确定分句
    public int start_time { get; set; }
    public int end_time { get; set; }
    public string text { get; set; }
}

/// <summary>
/// 客户端初始化请求参数（官方标准三层结构：user/audio/request）
/// </summary>
public class FullClientRequest
{
    public UserInfo user { get; set; } = new UserInfo();
    public AudioConfig audio { get; set; } = new AudioConfig();
    public RequestConfig request { get; set; } = new RequestConfig();
}

public class UserInfo
{
    public string uid = "unity_client_001"; // 自定义用户标识（官方建议IMEI/MAC）
}

public class AudioConfig
{
    public string format = "pcm"; // 仅支持pcm/wav/ogg/mp3，官方推荐pcm
    public int rate = 16000; // 官方仅支持16000Hz
    public int bits = 16; // 官方仅支持16bit
    public int channel = 1; // 官方默认1（单声道），仅支持1/2
    public string language = "zh-CN"; // 仅流式输入模式支持该参数
}

public class RequestConfig
{
    public string model_name = "bigmodel"; // 官方固定值，无其他可选
    public bool enable_itn = true; // 开启文本规范化（官方默认true）
    public bool enable_punc = true; // 开启自动标点（官方默认true）
    public bool show_utterances = true; // 显示分句信息（需开启）
    public string result_type = "full"; // 全量返回（官方默认）
    public bool enable_ddc = false; // 语义顺滑（官方默认false）
}

/// <summary>
/// 服务端错误消息模型（官方0b1111类型消息专用）
/// </summary>
public class VolcASRErrorResponse
{
    public int code { get; set; }
    public string message { get; set; }
}
#endregion

public class VolcStreamingASROfficial : MonoBehaviour
{
    [Header("🔧 模式选择（官方标准）")]
    public bool useBidirectionalStreaming = true; // true=双向流式  false=流式输入
    public bool useOptimizeBidirectional = false; // true=双向流式优化版（bigmodel_async，官方推荐）
    [Header("📜 资源ID（官方豆包流式2.0，二选一）")]
    public bool useHourVersion = true; // true=小时版  false=并发版
    [Header("📁 本地音频配置（必填，官方16k/16bit/单声道）")]
    public string localWavPath = "Assets/StreamingAssets/test.wav";
    [Header("🖥️ 界面显示（可选绑定）")]
    public Text logText; // 日志显示
    public RawImage imageDisplay; // 预留图片显示

    // 系统环境变量名称（可自定义）
    private const string ENV_VOLC_APP_KEY = "VOLC_APP_KEY";
    private const string ENV_VOLC_ACCESS_KEY = "VOLC_ACCESS_KEY";
    
    // 从系统变量读取的密钥（核心修改）
    private string appKey;
    private string accessKey;

    // 官方核心配置（严格按2025.12.01文档）
    private string WS_URL;
    private string RESOURCE_ID;
    private readonly int PACKAGE_DURATION = 200; // 官方双向流式最优200ms/包
    private readonly int SEND_INTERVAL = 200; // 官方推荐100~200ms间隔
    private readonly int HEADER_SIZE = 4; // 官方固定4字节协议头
    private readonly int SEQUENCE_SIZE = 4; // 官方服务端响应必带4字节Sequence

    // WebSocket核心实例
    private WebSocket _webSocket;
    // 识别结果与连接标识
    private string _finalAsrText = string.Empty;
    private string _connectId; // 官方X-Api-Connect-Id，UUID生成
    private string _serverLogId = "低版本NativeWebSocket无法获取"; // 低版本拿不到Header，标注说明

    // WebSocket关闭码常量（仅用于日志，无实际参数传递）
    private const int WS_CLOSE_NORMAL = 1000; // 正常关闭
    private const int WS_CLOSE_ABNORMAL = 1006; // 异常断开（用户遇到的1006）
    private const int WS_CLOSE_POLICY_VIOLATION = 1008; // 策略违规（403）

    #region 初始化：读取系统变量+严格按官方规范适配配置
    private void Awake()
    {
        // 核心修改1：从系统环境变量读取密钥（优先于手动配置）
        ReadVolcKeysFromEnv();

        // 1. 生成官方要求的唯一连接ID（UUID，无横杠）
        _connectId = Guid.NewGuid().ToString("N");

        // 2. 按模式适配官方v3标准接口地址（2025.12.01文档）
        if (useOptimizeBidirectional)
        {
            WS_URL = "wss://openspeech.bytedance.com/api/v3/sauc/bigmodel_async"; // 双向流式优化版（官方推荐）
        }
        else if (useBidirectionalStreaming)
        {
            WS_URL = "wss://openspeech.bytedance.com/api/v3/sauc/bigmodel"; // 标准双向流式
        }
        else
        {
            WS_URL = "wss://openspeech.bytedance.com/api/v3/sauc/bigmodel_nostream"; // 流式输入
        }

        // 3. 适配官方豆包流式2.0的ResourceId（2025.12.01文档）
        if (useHourVersion)
        {
            RESOURCE_ID = "volc.seedasr.sauc.duration"; // 小时版
        }
        else
        {
            RESOURCE_ID = "volc.seedasr.sauc.concurrent"; // 并发版
        }

        // 4. 官方要求的基础校验（密钥/音频文件）
        BasicCheck();
    }

    // 核心修改2：从系统环境变量读取火山引擎密钥
    private void ReadVolcKeysFromEnv()
    {
        // 读取系统环境变量（Windows：此电脑→属性→高级→环境变量；Mac/Linux：终端export）
        appKey = Environment.GetEnvironmentVariable(ENV_VOLC_APP_KEY);
        accessKey = Environment.GetEnvironmentVariable(ENV_VOLC_ACCESS_KEY);

        // 容错：读取不到时提示用户配置
        if (string.IsNullOrEmpty(appKey))
        {
            LogError($"❌ 未读取到系统环境变量 {ENV_VOLC_APP_KEY}！");
            LogError("   Windows配置方法：右键此电脑→属性→高级系统设置→环境变量→新建系统变量");
            LogError("   Mac/Linux配置方法：终端执行 export VOLC_APP_KEY=你的密钥（临时），或写入~/.bash_profile（永久）");
        }
        if (string.IsNullOrEmpty(accessKey))
        {
            LogError($"❌ 未读取到系统环境变量 {ENV_VOLC_ACCESS_KEY}！");
            LogError("   Windows配置方法：右键此电脑→属性→高级系统设置→环境变量→新建系统变量");
            LogError("   Mac/Linux配置方法：终端执行 export VOLC_ACCESS_KEY=你的密钥（临时），或写入~/.bash_profile（永久）");
        }
        else
        {
            Log($"✅ 成功读取系统变量 | {ENV_VOLC_APP_KEY}：{appKey.Substring(0, Math.Min(8, appKey.Length))}... | {ENV_VOLC_ACCESS_KEY}：{accessKey.Substring(0, Math.Min(8, accessKey.Length))}...");
        }
    }

    // NativeWebSocket官方要求：每帧调度消息队列，防止消息堆积
    private void Update()
    {
#if !UNITY_WEBGL || UNITY_EDITOR
        if (_webSocket != null)
        {
            try
            {
                _webSocket.DispatchMessageQueue();
            }
            catch (Exception e)
            {
                LogError($"❌ 消息队列调度异常：{e.Message}");
            }
        }
#endif
    }

    // 销毁时按官方规范关闭WebSocket，避免连接泄漏（核心修改3：终极适配无参Close）
    private async void OnDestroy()
    {
        if (_webSocket != null && _webSocket.State != WebSocketState.Closed)
        {
            await CloseWebSocketAsync();
            Log($"🔌 WebSocket已关闭 | 连接ID：{_connectId} | 服务端LogId：{_serverLogId}");
        }
    }

    // 异步关闭WebSocket（核心修改3：终极适配最老版本，仅无参Close）
    private async Task CloseWebSocketAsync()
    {
        try
        {
            // 最老版本NativeWebSocket仅支持无参Close，彻底移除所有参数
            await _webSocket.Close();
        }
        catch (Exception e)
        {
            LogError($"❌ 关闭WebSocket异常：{e.Message}");
        }
    }

    // 基础校验（官方要求的前置条件）
    private void BasicCheck()
    {
        if (string.IsNullOrEmpty(appKey) || string.IsNullOrEmpty(accessKey))
        {
            LogError("❌ 请先配置系统环境变量 VOLC_APP_KEY 和 VOLC_ACCESS_KEY！");
            return;
        }
        if (!File.Exists(localWavPath))
        {
            LogError($"❌ 音频文件不存在：{localWavPath} | 要求：16k/16bit/单声道WAV");
            return;
        }
        Log($"✅ 初始化完成 | 模式：{(useOptimizeBidirectional ? "双向流式优化版" : (useBidirectionalStreaming ? "标准双向流式" : "流式输入"))}");
        Log($"✅ 官方配置 | 接口：{WS_URL} | ResourceId：{RESOURCE_ID} | 连接ID：{_connectId}");
    }
    #endregion

    #region 主流程：右键直接运行（官方标准交互流程）
    [ContextMenu("🚀 运行流式ASR全流程（官方标准）")]
    public async void RunFullWorkflow()
    {
        ClearLog();
        Log("=== 火山引擎流式ASR（2025.12.01官方标准）开始 ===");

        // 1. 解析本地WAV为PCM（兼容非标准44字节头，输出官方要求的裸PCM）
        byte[] pcmData = ParseWavToPcm(localWavPath);
        if (pcmData == null)
        {
            LogError("❌ PCM解析失败，流程终止");
            return;
        }
        Log($"✅ WAV解析完成 | PCM大小：{pcmData.Length / 1024}KB | 采样率：16000Hz | 位深：16bit | 单声道");

        // 2. 执行流式ASR识别（含官方规范的推流/解析逻辑）
        bool asrSuccess = await StreamingASRRecognize(pcmData);
        if (!asrSuccess)
        {
            LogError($"❌ ASR识别失败 | 排错线索：连接ID={_connectId} | 服务端LogId={_serverLogId}");
            return;
        }
        Log($"🎉 ASR识别成功 | 最终结果：{_finalAsrText}");
        Log($"=== 火山引擎流式ASR流程结束 | 连接ID：{_connectId} | 服务端LogId：{_serverLogId} ===");
    }

    // 测试火山引擎域名连通性（官方排错第一步）
    [ContextMenu("🌐 测试火山引擎域名连通性（官方排错）")]
    public void TestNetworkConnection()
    {
        StartCoroutine(TestConnectionCoroutine());
    }
    #endregion

    #region 核心：WAV转PCM（严格输出官方要求的16k/16bit/单声道裸PCM）
    private byte[] ParseWavToPcm(string wavPath)
    {
        try
        {
            byte[] wavData = File.ReadAllBytes(wavPath);

            // 校验WAV头最小长度（官方要求合法WAV）
            if (wavData.Length < 44)
            {
                LogError("❌ WAV文件损坏：头文件长度不足44字节");
                return null;
            }

            // 解析并校验WAV格式（强制匹配官方要求）
            int sampleRate = BinaryPrimitives.ReadInt32LittleEndian(wavData.AsSpan(24, 4));
            int bitDepth = BinaryPrimitives.ReadInt16LittleEndian(wavData.AsSpan(34, 2));
            int channels = BinaryPrimitives.ReadInt16LittleEndian(wavData.AsSpan(22, 2));

            if (sampleRate != 16000)
            {
                LogError($"❌ 采样率不匹配：官方要求16000Hz，当前{sampleRate}Hz");
                return null;
            }
            if (bitDepth != 16)
            {
                LogError($"❌ 位深不匹配：官方要求16bit，当前{bitDepth}bit");
                return null;
            }
            if (channels != 1)
            {
                LogError($"❌ 声道不匹配：官方要求单声道，当前{channels}声道");
                return null;
            }

            // 动态定位data块（兼容非标准WAV头，提取裸PCM）
            int dataStart = -1;
            for (int i = 0; i < wavData.Length - 4; i++)
            {
                if (Encoding.ASCII.GetString(wavData, i, 4) == "data")
                {
                    dataStart = i + 8; // "data"标识(4B) + 数据长度(4B) = 偏移8B
                    break;
                }
            }
            if (dataStart == -1)
            {
                LogError("❌ 未找到WAV的data块，文件格式错误");
                return null;
            }

            // 提取裸PCM数据（官方要求的推流格式）
            byte[] pcmData = new byte[wavData.Length - dataStart];
            Array.Copy(wavData, dataStart, pcmData, 0, pcmData.Length);
            Log($"🔍 WAV解析详情 | data块起始：{dataStart} | PCM原始长度：{pcmData.Length}字节");

            return pcmData;
        }
        catch (Exception e)
        {
            LogError($"❌ WAV解析异常：{e.Message}\n{e.StackTrace}");
            return null;
        }
    }
    #endregion

    #region 核心：流式ASR推流（完全按官方2025.12.01交互规范实现）
    private async Task<bool> StreamingASRRecognize(byte[] pcmData)
    {
        // 重置识别结果
        _finalAsrText = string.Empty;

        // 官方推荐：网络波动时重试（最多3次）
        int retryCount = 0;
        bool connectSuccess = false;
        while (retryCount < 3 && !connectSuccess)
        {
            try
            {
                // 清理旧连接（避免连接冲突）
                if (_webSocket != null)
                {
                    await CloseWebSocketAsync();
                    _webSocket = null;
                    await Task.Delay(500);
                }

                // 1. 构建官方要求的鉴权Header（核心：解决1006鉴权失败）
                Dictionary<string, string> authHeaders = new Dictionary<string, string>()
                {
                    { "X-Api-App-Key", appKey },
                    { "X-Api-Access-Key", accessKey },
                    { "X-Api-Resource-Id", RESOURCE_ID },
                    { "X-Api-Connect-Id", _connectId }
                };

                // 打印鉴权头（脱敏，避免密钥泄露）
                Log($"🔍 第{retryCount+1}次建连 | 鉴权头（脱敏）：");
                Log($"   X-Api-App-Key：{appKey.Substring(0, Math.Min(8, appKey.Length))}...");
                Log($"   X-Api-Access-Key：{accessKey.Substring(0, Math.Min(8, accessKey.Length))}...");
                Log($"   X-Api-Resource-Id：{RESOURCE_ID}");

                // 2. 创建WebSocket实例（带官方鉴权Header）
                _webSocket = new WebSocket(WS_URL, authHeaders);
                // 注册官方要求的回调（仅保留低版本支持的）
                _webSocket.OnOpen += OnWsOpen;
                _webSocket.OnMessage += OnWsMessage;
                _webSocket.OnError += OnWsError;
                _webSocket.OnClose += OnWsClose;

                // 3. 发起WebSocket建连（异步，NativeWebSocket推荐）
                Log($"🔗 第{retryCount+1}次连接官方接口：{WS_URL}");
                await _webSocket.Connect();

                // 等待连接稳定（官方建议握手后短暂等待）
                int waitTick = 0;
                while (_webSocket.State != WebSocketState.Open && waitTick < 10)
                {
                    await Task.Delay(100);
                    waitTick++;
                }

                // 4. 校验连接状态
                if (_webSocket.State == WebSocketState.Open)
                {
                    Log($"✅ 第{retryCount+1}次建连成功 | WebSocket状态：{_webSocket.State}");
                    connectSuccess = true;
                }
                else
                {
                    LogError($"❌ 第{retryCount+1}次建连失败 | 最终状态：{_webSocket.State}");
                    retryCount++;
                    await Task.Delay(1000); // 重试间隔1秒
                }
            }
            catch (Exception connectEx)
            {
                LogError($"❌ 第{retryCount+1}次建连异常：{connectEx.Message}\n{connectEx.StackTrace}");
                retryCount++;
                await Task.Delay(1000);
            }
        }

        // 3次重试均失败，按官方文档提示排错
        if (!connectSuccess)
        {
            LogError("❌ 3次建连均失败 | 官方排错建议：");
            LogError("  1. 核对系统变量 VOLC_APP_KEY/VOLC_ACCESS_KEY 是否正确（无多余空格）");
            LogError("  2. 检查ResourceId是否匹配豆包流式2.0（volc.seedasr.sauc.*）");
            LogError("  3. 测试网络是否能访问openspeech.bytedance.com（右键执行域名测试）");
            LogError("  4. 确认账号已实名认证+开通ASR服务+有可用额度");
            return false;
        }

        try
        {
            // 5. 发送官方第一个请求：Full Client Request（初始化请求）
            Log("📤 发送官方初始化请求（Full Client Request）");
            byte[] initData = PackFullClientRequest();
            if (initData == null || initData.Length == 0)
            {
                LogError("❌ 初始化数据包封装失败，流程终止");
                return false;
            }
            await _webSocket.Send(initData);
            Log($"✅ 初始化请求发送成功 | 数据包大小：{initData.Length}字节");
            await Task.Delay(500); // 官方建议初始化后等待服务端就绪

            // 6. 校验PCM数据有效性
            if (pcmData == null || pcmData.Length == 0)
            {
                LogError("❌ PCM数据为空，无法推流");
                return false;
            }

            // 7. 按官方规范分包（200ms/包，双向流式最优）
            int packageSize = 16000 * 2 * PACKAGE_DURATION / 1000; // 200ms PCM大小：6400字节
            int totalPackages = (int)Math.Ceiling((double)pcmData.Length / packageSize);
            Log($"📦 按官方规范分包 | 总包数：{totalPackages} | 单包大小：{packageSize}字节 | 发包间隔：{SEND_INTERVAL}ms");

            // 8. 逐包发送音频数据（Audio Only Request，官方标准）
            for (int i = 0; i < totalPackages; i++)
            {
                // 实时校验连接状态，断开则终止
                if (_webSocket.State != WebSocketState.Open)
                {
                    LogError($"❌ 推流中WebSocket断开 | 状态：{_webSocket.State} | 已发送{i}/{totalPackages}包");
                    return false;
                }

                // 提取当前包PCM数据（最后一包取剩余数据）
                int currentSize = i == totalPackages - 1 ? pcmData.Length - i * packageSize : packageSize;
                byte[] currentPcm = new byte[currentSize];
                Array.Copy(pcmData, i * packageSize, currentPcm, 0, currentSize);

                // 封装音频包（最后一包标记为官方负包：0b0010）
                bool isFinal = i == totalPackages - 1;
                byte[] audioData = PackAudioPackage(currentPcm, isFinal);

                // 异步发送音频包（避免数据包丢失）
                await _webSocket.Send(audioData);
                Log($"📤 发送音频包 [{i+1}/{totalPackages}] {(isFinal ? "【官方最后一包/负包】" : "")} | 包大小：{audioData.Length}字节");

                // 非最后一包按官方间隔发送
                if (!isFinal) await Task.Delay(SEND_INTERVAL);
            }

            // 9. 等待识别结果（按官方模式适配超时时间）
            int waitTime = useBidirectionalStreaming ? 10 : 15; // 双向流式10s，流式输入15s（官方流式输入需等最后一包）
            Log($"⏳ 等待服务端返回结果 | 超时时间：{waitTime}秒 | 模式：{(useBidirectionalStreaming ? "双向流式（实时返回）" : "流式输入（最后一包返回）")}");
            int waitCount = 0;
            while (string.IsNullOrEmpty(_finalAsrText) && waitCount < waitTime * 10)
            {
                await Task.Delay(100);
                waitCount++;
                if (waitCount % 10 == 0) Log($"⏳ 已等待{waitCount/10}秒，仍未收到识别结果...");
            }

            // 超时未收到结果，按官方文档排错
            if (string.IsNullOrEmpty(_finalAsrText))
            {
                LogError($"❌ {waitTime}秒未收到识别结果 | 官方排错建议：");
                LogError("  1. 检查音频包封装是否符合官方协议头规范");
                LogError("  2. 确认推流格式为16k/16bit/单声道裸PCM");
                LogError("  3. 查看服务端错误日志（OnWsMessage中解析的错误码）");
                return false;
            }

            return true;
        }
        catch (Exception e)
        {
            LogError($"❌ 推流/识别异常：{e.Message}\n{e.StackTrace}");
            return false;
        }
    }
    #endregion

    #region 协议封装：严格按官方4字节二进制协议头（2025.12.01文档）
    /// <summary>
    /// 封装官方Full Client Request（初始化请求）
    /// </summary>
    private byte[] PackFullClientRequest()
    {
        try
        {
            // 序列化官方标准三层JSON（user/audio/request）
            FullClientRequest req = new FullClientRequest();
            string json = JsonConvert.SerializeObject(req, Formatting.None);
            byte[] jsonBytes = Encoding.UTF8.GetBytes(json);

            // 官方4字节协议头（严格按位分配，2025.12.01文档）
            byte[] header = new byte[HEADER_SIZE];
            // Byte0：4位版本(0b0001) + 4位Header大小(0b0001) → 0x11（00010001）
            header[0] = 0x11;
            // Byte1：4位消息类型(0b0001=初始化请求) + 4位标志(0b0000=无) → 0x10（00010000）
            header[1] = 0x10;
            // Byte2：4位序列化(0b0001=JSON) + 4位压缩(0b0000=无) → 0x10（00010000）
            header[2] = 0x10;
            // Byte3：官方保留位，强制置0
            header[3] = 0x00;

            // 官方Payload Size：4字节大端序（无符号32位）
            byte[] payloadSize = new byte[4];
            BinaryPrimitives.WriteUInt32BigEndian(payloadSize.AsSpan(), (uint)jsonBytes.Length);

            // 拼接官方标准数据包：Header(4B) + PayloadSize(4B) + Payload(JSON)
            byte[] data = new byte[HEADER_SIZE + 4 + jsonBytes.Length];
            Buffer.BlockCopy(header, 0, data, 0, HEADER_SIZE);
            Buffer.BlockCopy(payloadSize, 0, data, HEADER_SIZE, 4);
            Buffer.BlockCopy(jsonBytes, 0, data, HEADER_SIZE + 4, jsonBytes.Length);

            // 打印初始化JSON（调试用，官方规范）
            Log($"🔍 官方初始化JSON：{json}");
            return data;
        }
        catch (Exception e)
        {
            LogError($"❌ 封装初始化请求异常：{e.Message}");
            return null;
        }
    }

    /// <summary>
    /// 封装官方Audio Only Request（音频包）
    /// </summary>
    private byte[] PackAudioPackage(byte[] pcmData, bool isFinal)
    {
        try
        {
            // 官方4字节协议头（严格按位分配）
            byte[] header = new byte[HEADER_SIZE];
            // Byte0：固定0x11（版本0b0001 + Header大小0b0001）
            header[0] = 0x11;
            // Byte1：4位消息类型(0b0010=音频包) + 4位标志（0b0000=普通包/0b0010=最后一包）
            header[1] = isFinal ? (byte)0x22 : (byte)0x20;
            // Byte2：4位序列化(0b0000=无) + 4位压缩(0b0000=无) → 0x00
            header[2] = 0x00;
            // Byte3：保留位强制置0
            header[3] = 0x00;

            // 官方Payload Size：4字节大端序
            byte[] payloadSize = new byte[4];
            BinaryPrimitives.WriteUInt32BigEndian(payloadSize.AsSpan(), (uint)pcmData.Length);

            // 拼接官方标准音频包：Header(4B) + PayloadSize(4B) + Payload(裸PCM)
            byte[] data = new byte[HEADER_SIZE + 4 + pcmData.Length];
            Buffer.BlockCopy(header, 0, data, 0, HEADER_SIZE);
            Buffer.BlockCopy(payloadSize, 0, data, HEADER_SIZE, 4);
            Buffer.BlockCopy(pcmData, 0, data, HEADER_SIZE + 4, pcmData.Length);

            return data;
        }
        catch (Exception e)
        {
            LogError($"❌ 封装音频包异常：{e.Message}");
            return null;
        }
    }
    #endregion

    #region WebSocket回调：适配最老版本NativeWebSocket
    /// <summary>
    /// WebSocket握手成功（官方鉴权通过）
    /// </summary>
    private void OnWsOpen()
    {
        Log("✅ WebSocket握手成功 | 官方鉴权通过（Header校验成功）");
    }

    /// <summary>
    /// 接收服务端二进制消息（按官方类型解析：结果/错误）
    /// </summary>
    private void OnWsMessage(byte[] data)
    {
        Log($"📥 收到服务端二进制消息 | 数据长度：{data.Length}字节");
        if (data.Length < HEADER_SIZE)
        {
            LogError("❌ 服务端消息过短：不足4字节协议头，丢弃");
            return;
        }

        // 解析官方4字节协议头，获取消息类型
        byte header1 = data[1];
        int msgType = (header1 & 0xF0) >> 4; // 取Byte1高4位：消息类型
        Log($"🔍 解析服务端消息类型 | 二进制：{Convert.ToString(msgType, 2).PadLeft(4, '0')} | 十进制：{msgType}");

        // 按官方消息类型分发解析
        switch (msgType)
        {
            case 0b1001: // 0x9：官方Full Server Response（识别结果）
                ParseServerResult(data);
                break;
            case 0b1111: // 0xF：官方Error Message（错误帧）
                ParseServerError(data);
                break;
            default:
                LogWarning($"⚠️ 收到未知服务端消息类型：{msgType}，暂不解析");
                break;
        }
    }

    /// <summary>
    /// 解析官方Full Server Response（识别结果，0x9类型）
    /// </summary>
    private void ParseServerResult(byte[] data)
    {
        try
        {
            // 官方数据包结构：Header(4B) + Sequence(4B) + PayloadSize(4B) + Payload(JSON)
            int payloadSizeStart = HEADER_SIZE + SEQUENCE_SIZE;
            if (data.Length < payloadSizeStart + 4)
            {
                LogError("❌ 识别结果数据包损坏：不足Header+Sequence+PayloadSize长度");
                return;
            }

            // 解析Sequence（官方要求记录，排错用）
            uint sequence = BinaryPrimitives.ReadUInt32BigEndian(data.AsSpan(HEADER_SIZE, SEQUENCE_SIZE));
            // 解析PayloadSize（4字节大端序）
            int payloadLen = (int)BinaryPrimitives.ReadUInt32BigEndian(data.AsSpan(payloadSizeStart, 4));
            Log($"🔍 解析识别结果 | Sequence：{sequence} | Payload长度：{payloadLen}字节");

            // 校验Payload有效性
            int payloadStart = payloadSizeStart + 4;
            if (payloadLen <= 0 || payloadStart + payloadLen > data.Length)
            {
                LogError($"❌ Payload长度异常：{payloadLen} | 数据总长度：{data.Length}");
                return;
            }

            // 反序列化识别结果（官方JSON格式）
            byte[] payload = new byte[payloadLen];
            Buffer.BlockCopy(data, payloadStart, payload, 0, payloadLen);
            string json = Encoding.UTF8.GetString(payload);
            Log($"📥 服务端识别结果JSON：{json}");

            VolcASRResponse res = JsonConvert.DeserializeObject<VolcASRResponse>(json);
            if (res?.result != null && !string.IsNullOrEmpty(res.result.text))
            {
                _finalAsrText = res.result.text;
                Log($"📌 识别结果更新 | Sequence：{sequence} | 文本：{_finalAsrText}");
                // 解析分句信息（如果开启show_utterances）
                if (res.result.utterances != null && res.result.utterances.Count > 0)
                {
                    foreach (var utt in res.result.utterances)
                    {
                        Log($"📌 分句信息 | 确定分句：{utt.definite} | 时间：{utt.start_time}-{utt.end_time}ms | 文本：{utt.text}");
                    }
                }
            }
            else
            {
                LogWarning($"⚠️ 服务端返回无识别文本，Sequence：{sequence}");
            }
        }
        catch (Exception e)
        {
            LogError($"❌ 解析识别结果异常：{e.Message}\n{e.StackTrace}");
        }
    }

    /// <summary>
    /// 解析官方Error Message（错误帧，0xF类型，官方排错核心）
    /// </summary>
    private void ParseServerError(byte[] data)
    {
        try
        {
            // 官方错误包结构：Header(4B) + ErrorCode(4B) + ErrorSize(4B) + ErrorMsg(UTF8)
            int errorCodeStart = HEADER_SIZE;
            int errorSizeStart = errorCodeStart + 4;
            if (data.Length < errorSizeStart + 4)
            {
                LogError("❌ 服务端错误包损坏：不足Header+ErrorCode+ErrorSize长度");
                return;
            }

            // 解析官方错误码和错误信息长度（均为4字节大端序）
            uint errorCode = BinaryPrimitives.ReadUInt32BigEndian(data.AsSpan(errorCodeStart, 4));
            int errorMsgLen = (int)BinaryPrimitives.ReadUInt32BigEndian(data.AsSpan(errorSizeStart, 4));
            Log($"🔍 解析服务端错误 | 错误码：{errorCode} | 错误信息长度：{errorMsgLen}字节");

            // 校验错误信息有效性
            int errorMsgStart = errorSizeStart + 4;
            if (errorMsgLen <= 0 || errorMsgStart + errorMsgLen > data.Length)
            {
                LogError($"❌ 服务端错误信息长度异常：{errorMsgLen} | 数据总长度：{data.Length}");
                return;
            }

            // 解析错误信息
            byte[] errorMsgBytes = new byte[errorMsgLen];
            Buffer.BlockCopy(data, errorMsgStart, errorMsgBytes, 0, errorMsgLen);
            string errorMsg = Encoding.UTF8.GetString(errorMsgBytes);
            LogError($"❌ 服务端返回错误 | 错误码：{errorCode} | 错误信息：{errorMsg} | 排错LogId：{_serverLogId}");

            // 官方常见错误码提示
            if (errorCode == 45000001) LogError("⚠️ 官方错误码说明：45000001=请求参数无效（缺失/值错误/重复请求）");
            if (errorCode == 45000002) LogError("⚠️ 官方错误码说明：45000002=空音频（推流的PCM数据为空）");
            if (errorCode == 45000151) LogError("⚠️ 官方错误码说明：45000151=音频格式不正确（非16k/16bit/单声道）");
            if (errorCode == 55000031) LogError("⚠️ 官方错误码说明：55000031=服务器繁忙（稍后重试）");
        }
        catch (Exception e)
        {
            LogError($"❌ 解析服务端错误异常：{e.Message}\n{e.StackTrace}");
        }
    }

    /// <summary>
    /// WebSocket错误回调
    /// </summary>
    private void OnWsError(string error)
    {
        LogError($"❌ WebSocket错误：{error} | 连接ID：{_connectId} | LogId：{_serverLogId}");
    }

    /// <summary>
    /// WebSocket关闭回调（仅记录状态码，无参数传递）
    /// </summary>
    private void OnWsClose(WebSocketCloseCode code)
    {
        int closeCode = (int)code;
        Log($"🔌 WebSocket关闭 | 状态码：{closeCode} | 描述：{code.ToString()} | 连接ID：{_connectId} | LogId：{_serverLogId}");
        
        // 1006异常断开（用户核心问题）
        if (closeCode == WS_CLOSE_ABNORMAL)
        {
            LogError("⚠️ 官方1006异常断开深度排错（按优先级）：");
            LogError("  1. 鉴权错误：系统变量 VOLC_APP_KEY/VOLC_ACCESS_KEY 填反/错误/过期，ResourceId不匹配");
            LogError("  2. 协议错误：数据包协议头不符合官方4字节位定义（代码已严格适配，可忽略）");
            LogError("  3. 网络错误：防火墙/代理拦截WSS(443端口)，无法访问openspeech.bytedance.com");
            LogError("  4. 账号错误：未实名认证/未开通ASR服务/额度耗尽/权限不足");
            LogError("  5. 接口错误：使用了非官方v3地址（代码已适配，可忽略）");
        }
        // 1008策略违规（403权限问题）
        else if (closeCode == WS_CLOSE_POLICY_VIOLATION)
        {
            LogError("⚠️ 403错误：账号无权限访问该服务，请检查服务开通状态");
        }
    }
    #endregion

    #region 工具方法：日志/清空/网络测试（官方排错辅助）
    private void Log(string msg)
    {
        Debug.Log($"[VolcASR | {DateTime.Now:HH:mm:ss}] {msg}");
        if (logText != null)
        {
            logText.text += $"\n{DateTime.Now:HH:mm:ss} | {msg}";
            // 限制日志长度，避免UI卡顿
            if (logText.text.Length > 8000) logText.text = logText.text.Substring(logText.text.Length - 8000);
        }
    }

    private void LogError(string msg)
    {
        Debug.LogError($"[VolcASR | {DateTime.Now:HH:mm:ss}] {msg}");
        if (logText != null)
        {
            logText.text += $"\n{DateTime.Now:HH:mm:ss} | ❌ {msg}";
            if (logText.text.Length > 8000) logText.text = logText.text.Substring(logText.text.Length - 8000);
        }
    }

    private void LogWarning(string msg)
    {
        Debug.LogWarning($"[VolcASR | {DateTime.Now:HH:mm:ss}] {msg}");
        if (logText != null)
        {
            logText.text += $"\n{DateTime.Now:HH:mm:ss} | ⚠️ {msg}";
            if (logText.text.Length > 8000) logText.text = logText.text.Substring(logText.text.Length - 8000);
        }
    }

    private void ClearLog()
    {
        if (logText != null) logText.text = string.Empty;
    }

    // 官方排错第一步：测试火山引擎域名连通性
    private IEnumerator TestConnectionCoroutine()
    {
        Log("🌐 开始测试火山引擎域名连通性（openspeech.bytedance.com）");
        UnityWebRequest request = UnityWebRequest.Head("https://openspeech.bytedance.com");
        request.timeout = 10;
        yield return request.SendWebRequest();

        if (request.isDone && request.responseCode == 200)
        {
            Log("✅ 域名连通性测试成功：可正常访问火山引擎ASR服务");
        }
        else
        {
            LogError($"❌ 域名连通性测试失败：{request.error} | 响应码：{request.responseCode}");
            LogError("⚠️ 网络排错建议：关闭代理/防火墙，检查443端口是否开放，切换网络（如手机热点）");
        }
        request.Dispose();
    }
    #endregion
}