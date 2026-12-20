using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using TV.Services.Http;
using TV.Services.Imaging;
using TV.Services.Vod.Native;

namespace TV.Controls;

public sealed partial class BilibiliLoginDialog : ContentDialog, IDisposable
{
    private readonly BilibiliAccountService _account;
    private CancellationTokenSource? _operation;
    private readonly int _initialRevision;
    private bool _hasStoredSession;
    private static int _active;
    private Func<bool>? _current;
    private SiteVerificationRequiredException? _challenge;
    private BilibiliLoginCode? _candidate;
    private bool _verifyRequested;
    private bool _completedChallenge;
    private int? _confirmedRevision;
    private int _displayedRevision;

    internal BilibiliLoginDialog(BilibiliAccountService account, XamlRoot root)
    {
        InitializeComponent();
        _account = account;
        _initialRevision = account.AccountRevision;
        _displayedRevision = _initialRevision;
        XamlRoot = root;
    }

    internal bool AccountChanged => _initialRevision != _account.AccountRevision;
    internal bool LoginConfirmed => (AccountChanged || _completedChallenge) &&
        _confirmedRevision == _account.AccountRevision && _account.HasLogin;

    // The account dialog must release DialogKit's gate before opening the official
    // verification page. Each attempt requires the user to explicitly request it.
    internal async Task ShowForOwnerAsync(FrameworkElement owner, Func<bool> current)
    {
        if (Interlocked.CompareExchange(ref _active, 1, 0) != 0) return;
        var root = XamlRoot;
        var stopped = false;
        bool Active() => !stopped && owner.IsLoaded && owner.XamlRoot == root && current();
        void Stop()
        {
            stopped = true;
            CancelOperation();
            if (IsLoaded) Hide();
        }
        void OnOwnerUnloaded(object sender, RoutedEventArgs args) => Stop();
        var watch = owner.DispatcherQueue.CreateTimer();
        watch.Interval = TimeSpan.FromMilliseconds(350);
        try
        {
            _current = Active;
            owner.Unloaded += OnOwnerUnloaded;
            watch.Tick += (_, _) =>
            {
                if (!Active()) { watch.Stop(); Stop(); }
                else if (IsLoaded && _candidate is { } login && (login.Expired || login.Revision != _account.AccountRevision))
                {
                    ForgetCandidate();
                    ScanStatus.Text = "扫码结果已失效，请重新扫码。";
                }
            };
            watch.Start();
            while (Active())
            {
                _verifyRequested = false;
                if (XamlRoot != root) XamlRoot = root;
                await DialogKit.ShowAsync(this);
                if (!_verifyRequested || !Active() || _challenge is not { } challenge ||
                    !BilibiliVodProvider.OfficialChallenge(challenge)) break;
                var revision = _account.AccountRevision;
                var selected = _candidate;
                bool Awaiting() => Active() && revision == _account.AccountRevision &&
                    ReferenceEquals(selected, _candidate) && (selected is null || selected.CanResume && selected.Revision == revision);
                var verify = new SiteVerificationDialog(App.Services, challenge, root);
                if (!await verify.ShowAsync(owner, Awaiting) || !Awaiting()) break;
                _completedChallenge = true;
                _challenge = null;
            }
        }
        finally
        {
            watch.Stop();
            owner.Unloaded -= OnOwnerUnloaded;
            _current = null;
            ForgetCandidate();
            Interlocked.Exchange(ref _active, 0);
        }
    }

    private void ForgetCandidate()
    {
        _candidate?.Discard();
        _candidate = null;
        _challenge = null;
        VerifyButton.Visibility = Visibility.Collapsed;
    }

    private void Prompt(SiteVerificationRequiredException challenge, BilibiliLoginCode? login)
    {
        _challenge = challenge;
        _candidate = login;
        QrImage.Source = null;
        QrFrame.Visibility = Visibility.Collapsed;
        AccountStatus.Text = login != null ? "新账号尚未确认，已保存的账号保持不变。" : "B 站要求安全验证。";
        ScanStatus.Text = login != null ? "请在 3 分钟内完成官方验证，再继续确认本次扫码。" : "验证完成后将重新检查登录状态。";
        VerifyButton.Visibility = Visibility.Visible;
    }

    private void OnVerifyClick(object sender, RoutedEventArgs e)
    {
        if (_current?.Invoke() != true || _challenge == null) return;
        _verifyRequested = true;
        Hide();
    }

    private async void OnOpened(ContentDialog sender, ContentDialogOpenedEventArgs args)
    {
        if (_current?.Invoke() != true) { Hide(); return; }
        var token = BeginOperation();
        VerifyButton.Visibility = Visibility.Collapsed;
        ScanButton.IsEnabled = false;
        ScanStatus.Text = "";
        AccountStatus.Text = "正在检查登录状态…";
        var candidate = _candidate;
        _candidate = null;
        var revision = _account.AccountRevision;
        try
        {
            if (candidate != null)
            {
                var result = await _account.ResumeLoginAsync(candidate, token);
                token.ThrowIfCancellationRequested();
                if (result.State == BilibiliLoginState.SignedIn)
                {
                    if (candidate.Revision + 1 != _account.AccountRevision) throw new BilibiliSessionExpiredException();
                    _hasStoredSession = true;
                    SetAccount(result.AccountName);
                }
                else AccountStatus.Text = "扫码结果已失效，请重新扫码。";
                return;
            }
            _hasStoredSession = await _account.HasStoredSessionAsync(token);
            token.ThrowIfCancellationRequested();
            if (revision != _account.AccountRevision) throw new BilibiliSessionExpiredException();
            _displayedRevision = revision;
            ShowSignOutAction();
            var name = await _account.GetAccountNameAsync(token);
            if (token.IsCancellationRequested) return;
            if (revision != _account.AccountRevision) throw new BilibiliSessionExpiredException();
            SetAccount(name);
            if (name is null) await ShowQrAsync();
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { }
        catch (SiteVerificationRequiredException challenge) when (BilibiliVodProvider.OfficialChallenge(challenge))
        {
            if (!token.IsCancellationRequested) Prompt(challenge, candidate);
        }
        catch (Exception)
        {
            if (!token.IsCancellationRequested)
            {
                AccountStatus.Text = "暂时无法检查 B 站账号。";
                ScanStatus.Text = "可以扫码重新登录。";
            }
        }
        finally
        {
            if (candidate != null && !ReferenceEquals(candidate, _candidate)) candidate.Discard();
            if (!token.IsCancellationRequested) ScanButton.IsEnabled = true;
        }
    }

    private async void OnScanClick(object sender, RoutedEventArgs e) => await ShowQrAsync();

    private async Task ShowQrAsync()
    {
        ForgetCandidate();
        _confirmedRevision = null;
        var token = BeginOperation();
        BilibiliLoginCode? pending = null;
        ScanButton.IsEnabled = false;
        QrImage.Source = null;
        QrFrame.Visibility = Visibility.Visible;
        QrProgress.IsActive = true;
        ScanStatus.Text = "正在向 B 站获取二维码…";
        try
        {
            var login = await _account.CreateQrAsync(token);
            pending = login;
            var image = await BitmapImages.FromBytesAsync(login.Image, token);
            token.ThrowIfCancellationRequested();
            QrImage.Source = image;
            QrProgress.IsActive = false;
            ScanButton.Content = "刷新二维码";
            ScanButton.IsEnabled = true;
            ScanStatus.Text = "请用哔哩哔哩 App 扫码。";
            while (!token.IsCancellationRequested)
            {
                await Task.Delay(1800, token);
                var result = await _account.PollAsync(login, token);
                token.ThrowIfCancellationRequested();
                if (result.State == BilibiliLoginState.WaitingForScan) continue;
                if (result.State == BilibiliLoginState.WaitingForConfirmation)
                {
                    ScanStatus.Text = "已扫码，请在手机确认。";
                    continue;
                }
                if (result.State == BilibiliLoginState.SignedIn)
                {
                    if (login.Revision + 1 != _account.AccountRevision) throw new BilibiliSessionExpiredException();
                    _hasStoredSession = true;
                    SetAccount(result.AccountName);
                    return;
                }
                QrImage.Source = null;
                QrFrame.Visibility = Visibility.Collapsed;
                ScanStatus.Text = "二维码已过期，请刷新后扫码。";
                return;
            }
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { }
        catch (SiteVerificationRequiredException challenge) when (BilibiliVodProvider.OfficialChallenge(challenge))
        {
            if (!token.IsCancellationRequested) Prompt(challenge, pending);
        }
        catch (Exception)
        {
            if (!token.IsCancellationRequested)
            {
                QrImage.Source = null;
                QrFrame.Visibility = Visibility.Collapsed;
                ScanStatus.Text = "B 站扫码登录未完成，请刷新二维码重试。";
            }
        }
        finally
        {
            if (pending != null && !ReferenceEquals(pending, _candidate)) pending.Discard();
            if (!token.IsCancellationRequested)
            {
                ScanButton.IsEnabled = true;
                QrProgress.IsActive = false;
            }
        }
    }

    private async void OnSignOutClick(object sender, RoutedEventArgs e)
    {
        ForgetCandidate();
        _confirmedRevision = null;
        var token = BeginOperation();
        ScanButton.IsEnabled = SignOutButton.IsEnabled = false;
        QrProgress.IsActive = false;
        QrFrame.Visibility = Visibility.Collapsed;
        QrImage.Source = null;
        try
        {
            await _account.SignOutAsync(_displayedRevision, token);
            token.ThrowIfCancellationRequested();
            if (_displayedRevision + 1 != _account.AccountRevision) throw new BilibiliSessionExpiredException();
            _hasStoredSession = false;
            SetAccount(null);
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { }
        catch (Exception) { if (!token.IsCancellationRequested) ScanStatus.Text = "退出登录失败，请重试。"; }
        finally { if (!token.IsCancellationRequested) ScanButton.IsEnabled = SignOutButton.IsEnabled = true; }
    }

    private void ShowSignOutAction() => SignOutButton.Visibility = _hasStoredSession ? Visibility.Visible : Visibility.Collapsed;

    private void SetAccount(string? name)
    {
        _displayedRevision = _account.AccountRevision;
        _confirmedRevision = name is null ? null : _account.AccountRevision;
        AccountStatus.Text = name is not null ? $"已登录 B 站 · {name}" : _hasStoredSession ? "登录已失效，请重新扫码" : "未登录 B 站";
        ScanButton.Content = name is null ? "扫码登录" : "切换账号";
        ShowSignOutAction();
        QrFrame.Visibility = Visibility.Collapsed;
        QrImage.Source = null;
        ScanStatus.Text = string.Empty;
    }

    private CancellationToken BeginOperation()
    {
        CancelOperation();
        _operation = new CancellationTokenSource();
        return _operation.Token;
    }

    private void CancelOperation()
    {
        _operation?.Cancel();
        _operation?.Dispose();
        _operation = null;
    }

    private void OnClosing(ContentDialog sender, ContentDialogClosingEventArgs args)
    {
        CancelOperation();
        if (!_verifyRequested) ForgetCandidate();
    }

    private void OnClosed(ContentDialog sender, ContentDialogClosedEventArgs args)
    {
        CancelOperation();
        QrImage.Source = null;
    }

    public void Dispose()
    {
        CancelOperation();
        ForgetCandidate();
    }
}
