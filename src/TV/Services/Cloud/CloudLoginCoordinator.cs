using CommunityToolkit.Mvvm.ComponentModel;
using Microsoft.UI.Dispatching;
using Microsoft.UI.Xaml.Media.Imaging;
using TV.Models;
using TV.Services.Imaging;

namespace TV.Services.Cloud;

public sealed partial class CloudLoginCoordinator : ObservableObject, IDisposable
{
    private readonly CloudDriveService _cloud;
    private readonly DispatcherQueue _dispatcher;
    private CancellationTokenSource? _lifetime;
    private CancellationToken _account;
    private CloudLoginSession? _session;
    private object? _owner;
    private EventHandler<CloudProviderKind>? _succeeded;
    private bool _disposed;

    public CloudLoginCoordinator(CloudDriveService cloud, DispatcherQueue dispatcher)
    {
        _cloud = cloud;
        _dispatcher = dispatcher;
    }

    [ObservableProperty] private CloudProviderKind _provider;
    [ObservableProperty] private bool _isActive;
    [ObservableProperty] private bool _isBusy;
    [ObservableProperty] private bool _isWebLogin;
    [ObservableProperty] private BitmapImage? _qrImage;
    [ObservableProperty] private string _webLoginUrl = string.Empty;
    [ObservableProperty] private string _status = string.Empty;

    // The same coordinator serves settings, the drive page and playback. A new
    // panel gets a unique identity even if the provider and page have not changed.
    internal bool TryAcquire(object owner, CloudProviderKind provider, EventHandler<CloudProviderKind> succeeded)
    {
        if (_disposed || _owner != null || !_dispatcher.HasThreadAccess) return false;
        _owner = owner;
        _succeeded = succeeded;
        Provider = provider;
        Status = string.Empty;
        return true;
    }

    internal bool Owns(object owner) => _owner != null && ReferenceEquals(_owner, owner);

    internal async Task StartAsync(object owner)
    {
        if (!Owns(owner) || IsBusy || !_dispatcher.HasThreadAccess) return;
        var provider = Provider;
        CancelSession();
        _lifetime = new CancellationTokenSource();
        var token = _lifetime.Token;
        IsActive = true;
        IsBusy = true;
        IsWebLogin = false;
        QrImage = null;
        WebLoginUrl = string.Empty;
        Status = "正在生成二维码…";
        try
        {
            _account = _cloud.AccountSession(provider);
            var session = await _cloud.Login.StartAsync(provider, token);
            if (token.IsCancellationRequested || !Owns(owner))
            {
                _cloud.Login.Cancel(session.Id);
                return;
            }
            _session = session;
            if (!session.IsWebLogin)
            {
                var image = await BitmapImages.FromBytesAsync(session.QrPng, token);
                token.ThrowIfCancellationRequested();
                QrImage = image;
                Status = session.Status;
                _ = PollAsync(session, token);
            }
            else
            {
                IsWebLogin = true;
                WebLoginUrl = session.Content;
                Status = session.Status;
            }
            IsBusy = false;
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { }
        catch (Exception)
        {
            if (!token.IsCancellationRequested)
            {
                CancelSession();
                Status = "暂时无法生成二维码，请稍后刷新。";
                IsBusy = false;
            }
        }
    }

    private async Task PollAsync(CloudLoginSession session, CancellationToken token)
    {
        try
        {
            while (!token.IsCancellationRequested && session.Status != "登录成功" && session.Status != "二维码已过期")
            {
                await Task.Delay(1800, token);
                await _cloud.Login.PollAsync(session.Id, token);
                token.ThrowIfCancellationRequested();
                if (!ReferenceEquals(_session, session)) return;
                Status = session.Status;
                if (session.Status == "登录成功")
                {
                    IsBusy = false;
                    QrImage = null;
                    NotifySucceeded(session.Provider, token);
                    break;
                }
                if (session.Status == "二维码已过期") QrImage = null;
            }
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { }
        catch (Exception)
        {
            if (!token.IsCancellationRequested)
            {
                Status = "登录未完成，请检查网络或刷新二维码重试。";
                QrImage = null;
                IsBusy = false;
            }
        }
        finally
        {
            _cloud.Login.Cancel(session.Id);
            if (ReferenceEquals(_session, session)) _session = null;
        }
    }

    internal async Task<bool> CompleteWebLoginAsync(object owner, string credential, CancellationToken cancellationToken = default)
    {
        if (!Owns(owner) || Provider != CloudProviderKind.Baidu || !IsActive || !IsWebLogin ||
            _lifetime is null || _account.IsCancellationRequested) return false;
        IsBusy = true;
        Status = "正在验证百度登录…";
        var lifetime = _lifetime;
        var account = _account;
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, lifetime.Token);
        var token = linked.Token;
        try
        {
            var valid = await _cloud.Login.VerifyBaiduCookieAsync(credential, token);
            token.ThrowIfCancellationRequested();
            if (!valid)
            {
                Status = "尚未检测到有效登录，请扫码确认后重试";
                return false;
            }
            await _cloud.CompleteLoginAsync(CloudProviderKind.Baidu, credential, account, token);
            token.ThrowIfCancellationRequested();
            if (!ReferenceEquals(_lifetime, lifetime)) return false;
            Status = "登录成功";
            NotifySucceeded(Provider, lifetime.Token);
            return true;
        }
        catch (OperationCanceledException) { throw; }
        catch (Exception ex)
        {
            if (ReferenceEquals(_lifetime, lifetime) && !token.IsCancellationRequested) Status = "登录验证失败：" + ex.Message;
            return false;
        }
        finally { if (ReferenceEquals(_lifetime, lifetime)) IsBusy = false; }
    }

    private void NotifySucceeded(CloudProviderKind provider, CancellationToken token)
    {
        void Notify()
        {
            if (!token.IsCancellationRequested && IsActive && Provider == provider && _owner is { } owner)
                _succeeded?.Invoke(owner, provider);
        }
        if (_dispatcher.HasThreadAccess) Notify();
        else _dispatcher.TryEnqueue(Notify);
    }

    internal void Release(object owner)
    {
        if (Owns(owner)) Close();
    }

    internal void Close()
    {
        _owner = null;
        _succeeded = null;
        CancelSession();
        IsActive = false;
        IsBusy = false;
        QrImage = null;
        WebLoginUrl = string.Empty;
    }

    private void CancelSession()
    {
        var lifetime = _lifetime;
        _lifetime = null;
        if (lifetime is not null)
        {
            lifetime.Cancel();
            lifetime.Dispose();
        }
        if (_session is not null) _cloud.Login.Cancel(_session.Id);
        _session = null;
    }

    public void Dispose()
    {
        _disposed = true;
        _owner = null;
        _succeeded = null;
        CancelSession();
    }
}
