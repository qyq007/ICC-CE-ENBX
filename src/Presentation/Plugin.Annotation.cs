using System.Globalization;
using System.Reflection;
using System.Windows;
using Ink_Canvas.Plugins;

namespace ICC.CE.ENBX;

public sealed partial class Plugin
{
    private PresentationSourceDescriptor? _annotationDescriptor;
    private object? _annotationState;
    private PropertyInfo? _annotationStatusProperty;
    private string _annotationSessionId = "";
    /// <summary>宿主是否已接管外部批注（新宿主）。接管后墨迹由网页按页管理，不再走宿主画布分页桥。</summary>
    private bool _externalAnnotationActive;
    private bool _autoEnteredAnnotationMode;
    private string? _toolModeBeforePresentation;

    /// <summary>
    /// 宿主较新时（SDK 暴露 SupportsExternalAnnotation / AnnotationStateChanged / AnnotationCommand /
    /// AnnotationStatus）把批注输入交给网页播放器接管；旧宿主（如 SDK 1.8.1.2）没有这些成员，
    /// 这里通过反射按需绑定，避免插件程序集在加载时因缺少类型而失败，并退回宿主自带的放映选择桥接。
    /// </summary>
    private void ConfigureWebAnnotation(PresentationSourceDescriptor descriptor)
    {
        _annotationDescriptor = descriptor;
        _annotationState = null;
        _annotationStatusProperty = null;
        _externalAnnotationActive = TryConfigureExternalAnnotation(descriptor);
        _autoEnteredAnnotationMode = false;

        if (!_externalAnnotationActive)
        {
            HostPlaybackSelectionBridge.Configure(descriptor, active => _webView?.SetElementSelection(active),
                message => _host?.Log(message));
        }
    }

    private bool TryConfigureExternalAnnotation(PresentationSourceDescriptor descriptor)
    {
        var type = descriptor.GetType();
        var supported = type.GetProperty("SupportsExternalAnnotation");
        var stateChanged = type.GetProperty("AnnotationStateChanged");
        var command = type.GetProperty("AnnotationCommand");
        var status = type.GetProperty("AnnotationStatus");

        if (supported?.PropertyType != typeof(bool)
            || stateChanged?.PropertyType is not { } stateDelegateType
            || !typeof(Delegate).IsAssignableFrom(stateDelegateType)
            || command?.PropertyType != typeof(Action<string>))
            return false;

        try
        {
            var handler = CreateAnnotationStateHandler(stateDelegateType);
            stateChanged.SetValue(descriptor, handler);
            command.SetValue(descriptor, new Action<string>(OnHostAnnotationCommand));
            supported.SetValue(descriptor, true);
            _annotationStatusProperty = status;
            return true;
        }
        catch (Exception ex)
        {
            _annotationStatusProperty = null;
            _host?.LogError("Failed to bind host external annotation API; using legacy selection bridge.", ex);
            return false;
        }
    }

    private Delegate CreateAnnotationStateHandler(Type delegateType)
    {
        var parameters = delegateType.GetMethod("Invoke")?.GetParameters();
        if (parameters is not { Length: 1 })
            throw new InvalidOperationException("Unexpected AnnotationStateChanged delegate signature.");

        var method = typeof(Plugin)
            .GetMethod(nameof(OnHostAnnotationStateCore), BindingFlags.Instance | BindingFlags.NonPublic)
            ?.MakeGenericMethod(parameters[0].ParameterType)
            ?? throw new InvalidOperationException("Annotation state handler was not found.");
        return Delegate.CreateDelegate(delegateType, this, method);
    }

    private void OnHostAnnotationStateCore<TState>(TState state)
        => OnHostAnnotationState(state);

    private void OnHostAnnotationState(object? state)
    {
        _annotationState = state;
        SendAnnotationState();
    }

    private void OnHostAnnotationCommand(string command)
    {
        if (_annotationSessionId.Length == 0) return;
        _webView?.PostAnnotation(new
        {
            type = "enbx:annotation-command", sessionId = _annotationSessionId,
            commandId = Guid.NewGuid().ToString("N"), command
        });
    }

    private void SendAnnotationState()
    {
        var state = _annotationState;
        if (state == null || _annotationSessionId.Length == 0) return;
        _webView?.PostAnnotation(new
        {
            type = "enbx:annotation-state", sessionId = _annotationSessionId,
            tool = GetAnnotationValue(state, "Tool", "play"),
            brush = new {
                color = GetAnnotationValue(state, "Color", "#e53935"),
                width = GetAnnotationValue(state, "Width", 4d),
                height = GetAnnotationValue(state, "Height", 4d),
                opacity = GetAnnotationValue(state, "Opacity", 1d),
                pressure = GetAnnotationValue(state, "Pressure", false),
                kind = GetAnnotationValue(state, "BrushKind", "pen"),
                tip = GetAnnotationValue(state, "Tip", "ellipse"),
                inkStyle = GetAnnotationValue(state, "InkStyle", 2),
                velocityMix = GetAnnotationValue(state, "VelocityMix", 0.45d),
                minDistanceScale = GetAnnotationValue(state, "MinDistanceScale", 0.5d),
                highlighterOverlap = GetAnnotationValue(state, "HighlighterOverlap", false),
                fadeEnabled = GetAnnotationValue(state, "FadeEnabled", false),
                fadeDelay = GetAnnotationValue(state, "FadeDelay", 3000d),
                fadeSpeed = GetAnnotationValue(state, "FadeSpeed", 1d),
                smoothing = GetAnnotationValue(state, "Smoothing", false),
                smoothingQuality = GetAnnotationValue(state, "SmoothingQuality", 2)
            },
            eraser = new {
                width = GetAnnotationValue(state, "EraserWidth", 64d),
                shape = GetAnnotationValue(state, "EraserShape", "rectangle")
            },
            frozen = GetAnnotationValue(state, "Frozen", false)
        });
    }

    private static T GetAnnotationValue<T>(object state, string name, T fallback)
    {
        try
        {
            var value = state.GetType().GetProperty(name, BindingFlags.Instance | BindingFlags.Public)?.GetValue(state);
            if (value is T typed) return typed;
            if (value != null && typeof(T) != typeof(string) && value is IConvertible)
                return (T)Convert.ChangeType(value, typeof(T), CultureInfo.InvariantCulture);
        }
        catch { }
        return fallback;
    }

    private void OnAnnotationMessage(EnbxWebMessage message)
    {
        if (message.Type == "enbx:annotation-ready")
        {
            if (message.ProtocolVersion != 1 || message.SessionId.Length == 0) return;
            _annotationSessionId = message.SessionId;
            SendAnnotationState();
            return;
        }
        if (message.SessionId != _annotationSessionId) return;
        if (message.Type == "enbx:annotation-status")
            UpdateHostAnnotationStatus(message);
        if (message.Type == "enbx:annotation-result" && !message.Success)
            _host?.Log("Web annotation command rejected: " + message.Error);
    }

    private void UpdateHostAnnotationStatus(EnbxWebMessage message)
    {
        var descriptor = _annotationDescriptor;
        var statusProperty = _annotationStatusProperty;
        if (descriptor == null || statusProperty == null) return;
        try
        {
            var statusType = statusProperty.PropertyType;
            var status = Activator.CreateInstance(statusType);
            if (status == null) return;
            SetAnnotationProperty(statusType, status, "Tool", message.State?.Tool ?? "play");
            SetAnnotationProperty(statusType, status, "CanUndo", message.CanUndo);
            SetAnnotationProperty(statusType, status, "CanRedo", message.CanRedo);
            SetAnnotationProperty(statusType, status, "Frozen", message.State?.Frozen == true);
            statusProperty.SetValue(descriptor, status);
        }
        catch { }
    }

    private static void SetAnnotationProperty(Type type, object target, string name, object value)
    {
        var property = type.GetProperty(name, BindingFlags.Instance | BindingFlags.Public);
        if (property == null || !property.CanWrite) return;
        if (value == null || property.PropertyType.IsInstanceOfType(value))
            property.SetValue(target, value);
    }

    /// <summary>
    /// 用户开启“进入课件后自动开启批注模式”时，在播放开始后切到画笔（批注）模式。
    /// 宿主更新放映状态可能晚于这里，因此稍后再确认一次工具模式，避免被异步流程覆盖。
    /// </summary>
    private void EnterHostAnnotationModeOnBegin()
    {
        var mainWindow = GetHostMainWindow();
        if (mainWindow == null) return;
        try
        {
            mainWindow.Dispatcher.BeginInvoke(new Action(() => _ = ApplyAutoEnterAnnotationModeAsync(mainWindow)),
                System.Windows.Threading.DispatcherPriority.ApplicationIdle);
        }
        catch (Exception ex)
        {
            _host?.LogError("Failed to schedule automatic annotation mode after presentation begin.", ex);
        }
    }

    private async Task ApplyAutoEnterAnnotationModeAsync(Window mainWindow)
    {
        try
        {
            if (!_presentationActive || !_hostOverlayApplied) return;
            if (ApplyHostAnnotationMode(mainWindow, enterAnnotation: true))
                _autoEnteredAnnotationMode = true;
            try { await Task.Delay(300); } catch { return; }
            if (!_presentationActive || !_hostOverlayApplied) return;
            var mode = GetHostMemberValue(mainWindow, "_currentToolMode") as string;
            if (mode == null || string.Equals(mode, "pen", StringComparison.OrdinalIgnoreCase))
                return;
            if (ApplyHostAnnotationMode(mainWindow, enterAnnotation: true))
                _autoEnteredAnnotationMode = true;
        }
        catch (Exception ex)
        {
            _host?.LogError("Failed to enable annotation mode automatically.", ex);
        }
    }

    /// <summary>
    /// 退出播放后，如果工具模式是本插件自动切到画笔的，则恢复回播放前的光标模式，
    /// 避免退出后仍停留在批注模式（同时恢复宿主的命中穿透状态）。
    /// </summary>
    private void RestoreHostToolModeAfterExit()
    {
        if (!_autoEnteredAnnotationMode) return;
        _autoEnteredAnnotationMode = false;
        var mainWindow = GetHostMainWindow();
        if (mainWindow == null) return;

        var previous = _toolModeBeforePresentation;
        if (string.Equals(previous, "pen", StringComparison.OrdinalIgnoreCase) ||
            string.Equals(previous, "color", StringComparison.OrdinalIgnoreCase))
            return;

        RunOnHostUiThread(mainWindow, () =>
        {
            if (_presentationActive || _hostOverlayApplied) return;
            ApplyHostAnnotationMode(mainWindow, enterAnnotation: false);
        });
    }

    private bool ApplyHostAnnotationMode(Window mainWindow, bool enterAnnotation)
    {
        if (enterAnnotation)
        {
            // 优先复用宿主画笔按钮入口：同时修正透明命中、画布可命中以及工具栏形态。
            if (TryInvokeHostMethod(mainWindow, "PenIcon_Click", new object?[] { null, null }, out _))
                return true;
            if (TryInvokeHostMethod(mainWindow, "SetAnnotationModeFromAutomation", new object?[] { true }, out _))
            {
                TryInvokeHostMethod(mainWindow, "ApplyCursorInputRouting", Array.Empty<object?>(), out _);
                return true;
            }
            return false;
        }

        if (TryInvokeHostMethod(mainWindow, "SetAnnotationModeFromAutomation", new object?[] { false }, out _))
        {
            TryInvokeHostMethod(mainWindow, "ApplyCursorInputRouting", Array.Empty<object?>(), out _);
            return true;
        }
        return TryInvokeHostMethod(mainWindow, "CursorIcon_Click", new object?[] { null, null }, out _);
    }
}

public sealed partial class EnbxWebViewLayer
{
    internal void PostAnnotation(object message)
    {
        if (!Dispatcher.CheckAccess())
        {
            Dispatcher.BeginInvoke(new Action(() => Post(message)));
            return;
        }
        Post(message);
    }
}
