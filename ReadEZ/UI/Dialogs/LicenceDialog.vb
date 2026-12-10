Option Strict On

' ====================================================================================================
'   LicenceDialog.vb - product licence window (replaces frmOnLineActivation, frmOfflineActivation
'   and frmMarketingMessage)
'
'   Three pages, chosen with the switch at the top:
'     Account  - sign in with a Thomson Software Solutions customer account; a free licence on the
'                account is activated for this computer (AccountLicenceService). The result is an
'                ordinary online activation, so it is checked and deactivated like one.
'     Online   - e-mail + licence key, Activate / Check / Deactivate (Thomson licence server)
'     Offline  - serial number, activation code, Deactivate, 3-day trial
'
'   StartUp mode : shown before the main window, only when the program may not run (as D-Chart:
'                  LicenceService.NeedsLicenceWindow). "Continue" is only available when the program
'                  may run; "Quit" closes the program. If the licence turns out to be fine the window
'                  closes by itself.
'   Info mode    : opened from the licence chip in the top bar (or Help > Licence). Shows the
'                  licence, and allows it to be checked, changed or deactivated.
'
'   All server calls are asynchronous so the window never freezes while the server is contacted.
' ====================================================================================================

Public Enum LicenceDialogMode
    StartUp
    Info
End Enum

Public Class LicenceDialog
    Inherits DialogBase

    ' The pages, in the order of the switch at the top. Account and Online are both online licences
    ' (LicenceService.IsOffline = False); only Offline changes the licence mode. The Account page is only there when
    ' switched on in Admin (AdminSettings.AccountLicensing_Enabled, while the CRM is in development) or when this
    ' computer is already licensed from an account; without it the switch is Online | Offline, as before.
    Private ReadOnly _showAccount As Boolean = AppHost.Admin IsNot Nothing AndAlso AppHost.Admin.AccountLicensing_Enabled OrElse
                                               LicenceService.Data?.OL_Server = LicenceServer.Crm
    Private ReadOnly TabAccount As Integer = If(_showAccount, 0, -1)
    Private ReadOnly TabOnline As Integer = If(_showAccount, 1, 0)
    Private ReadOnly TabOffline As Integer = If(_showAccount, 2, 1)

    Private ReadOnly _mode As LicenceDialogMode
    Private ReadOnly segKind As New SegmentedControl
    Private ReadOnly pageAccount As FlowLayoutPanel = Ui.Column()
    Private ReadOnly pageOnline As FlowLayoutPanel = Ui.Column()
    Private ReadOnly pageOffline As FlowLayoutPanel = Ui.Column()
    Private ReadOnly lblMessage As New Label
    Private ReadOnly btnContinue As ModernButton
    Private ReadOnly btnQuit As ModernButton
    Private _busy As Boolean
    Private _canRun As Boolean
    Private _quit As Boolean
    Private ReadOnly lblMarketing As New Label

    ' Account
    Private ReadOnly lblAccount As New Label
    ''' <summary>The licence key a licence from the account uses (as in the customer area), with Copy.</summary>
    Private ReadOnly rowAccountKey As FlowLayoutPanel = Ui.Row()
    Private ReadOnly lblAccountKey As New Label
    ''' <summary>The customer and address the account licence is for.</summary>
    Private ReadOnly lblAccountLicence As New Label
    Private ReadOnly btnSignIn As ModernButton = ModernButton.Create("licence.account.signIn", ButtonKind.Primary, Glyphs.Person)
    Private ReadOnly btnCancelSignIn As ModernButton = ModernButton.Create("common.cancel", ButtonKind.Secondary, Glyphs.Cancel)
    Private ReadOnly btnLicenceThis As ModernButton = ModernButton.Create("licence.account.licenceThis", ButtonKind.Primary, Glyphs.Accept)
    ''' <summary>"Don't have an account?..." with a link to the website on the company name.</summary>
    Private ReadOnly lblNoAccount As New LinkLabel
    Private Const WebsiteUrl As String = "https://thomson-software-solutions.com/support/"
    Private Const CompanyName As String = "Thomson Software Solutions"
    Private ReadOnly btnSignOut As ModernButton = ModernButton.Create("licence.account.signOut", ButtonKind.Ghost, Glyphs.Back)
    ''' <summary>Deactivates a licence from the account (on the new server), as Deactivate on the Online page.</summary>
    Private ReadOnly btnDeactivateAccount As ModernButton = ModernButton.Create("licence.deactivate", ButtonKind.Ghost, Glyphs.Cancel)
    ''' <summary>In place of Deactivate when the server says the account licence is no longer valid.</summary>
    Private ReadOnly btnRelicence As ModernButton = ModernButton.Create("licence.account.relicence", ButtonKind.Primary, Glyphs.Refresh)
    ''' <summary>The server said the saved account licence is no longer valid (expired, deactivated...).</summary>
    Private _accountLicenceInvalid As Boolean
    ''' <summary>Set while waiting for the user to sign in in the browser (Cancel stops waiting).</summary>
    Private _signInCts As Threading.CancellationTokenSource
    ' Which customer and address to licence the computer for: asked only when there is a choice.
    Private ReadOnly pnlChoice As FlowLayoutPanel = Ui.Column()
    ' Both the same width, as wide as the page's text
    Private ReadOnly cboCustomer As New FieldComboBox With {.Width = 560}
    Private ReadOnly cboAddress As New FieldComboBox With {.Width = 560}
    Private rowCustomer As Control
    Private rowAddress As Control
    ''' <summary>"Can't find your address?..." with the same link as lblNoAccount.</summary>
    Private ReadOnly lblAddressHint As New LinkLabel
    ''' <summary>The account's customers (GET /desktop/v1/customers), once fetched after signing in; Nothing before.</summary>
    Private _customers As AccountCustomers
    Private _fillingChoice As Boolean

    ''' <summary>An address in the address list: marked when no licence can be activated there.</summary>
    Private NotInheritable Class AddressItem
        Public ReadOnly Address As AccountAddress
        Public Sub New(address As AccountAddress)
            Me.Address = address
        End Sub
        Public Overrides Function ToString() As String
            Return If(Address.HasLicence, Address.ToString(), Address.ToString() & "   " & Loc.T("licence.account.noFreeLicenceHere"))
        End Function
    End Class

    ' Online
    Private ReadOnly txtEmail As New TextField
    Private ReadOnly txtKey As New TextField
    Private ReadOnly lblLicensedTo As New Label
    Private ReadOnly btnActivate As ModernButton = ModernButton.Create("licence.activate", ButtonKind.Primary, Glyphs.Accept)
    Private ReadOnly btnCheck As ModernButton = ModernButton.Create("licence.check", ButtonKind.Secondary, Glyphs.Refresh)
    Private ReadOnly btnDeactivateOnline As ModernButton = ModernButton.Create("licence.deactivate", ButtonKind.Ghost, Glyphs.Cancel)

    ' Offline
    Private ReadOnly lblSerial As New Label
    Private ReadOnly txtCode As New TextField
    Private ReadOnly lblOfflineExpiry As New Label
    Private ReadOnly btnActivateOffline As ModernButton = ModernButton.Create("licence.activate", ButtonKind.Primary, Glyphs.Accept)
    Private ReadOnly btnDeactivateOffline As ModernButton = ModernButton.Create("licence.deactivate", ButtonKind.Ghost, Glyphs.Cancel)
    Private ReadOnly btnTrial As ModernButton = ModernButton.Create("licence.trial", ButtonKind.Ghost, Glyphs.Info)

    Public Sub New(mode As LicenceDialogMode)
        _mode = mode
        SetTitle("licence.title", "licence.subtitle")
        ClientSize = New Size(640, 600)
        If mode = LicenceDialogMode.StartUp Then
            StartPosition = FormStartPosition.CenterScreen
            ShowInTaskbar = True
        End If

        Dim stack = Ui.Column()
        stack.Dock = DockStyle.Top
        If _showAccount Then segKind.SetOptions("licence.account", "licence.online", "licence.offline") Else segKind.SetOptions("licence.online", "licence.offline")
        segKind.Margin = New Padding(0, 4, 0, 16)
        stack.Controls.Add(segKind)
        BuildAccount()
        BuildOnline()
        BuildOffline()
        stack.Controls.Add(pageAccount)
        stack.Controls.Add(pageOnline)
        stack.Controls.Add(pageOffline)

        lblMessage.AutoSize = True
        lblMessage.MaximumSize = New Size(580, 0)
        lblMessage.Margin = New Padding(0, 12, 0, 0)
        lblMessage.Font = Fonts.Strong
        LabelStyle.SetCustom(lblMessage)
        stack.Controls.Add(lblMessage)
        lblMarketing.AutoSize = True
        lblMarketing.MaximumSize = New Size(580, 0)
        lblMarketing.Margin = New Padding(0, 10, 0, 0)
        LabelStyle.SetMuted(lblMarketing)
        stack.Controls.Add(lblMarketing)
        Body.Controls.Add(stack)

        If mode = LicenceDialogMode.StartUp Then
            btnContinue = AddFooterButton("licence.continue", ButtonKind.Primary, Glyphs.Forward)
            btnQuit = AddFooterButton("licence.quit", ButtonKind.Secondary)
            AddHandler btnContinue.Click, Sub() DialogResult = DialogResult.OK
            AddHandler btnQuit.Click, Sub()
                                          _quit = True
                                          DialogResult = DialogResult.Cancel
                                      End Sub
        Else
            btnContinue = AddFooterButton("common.close", ButtonKind.Primary)
            btnQuit = btnContinue
            AddHandler btnContinue.Click, Sub() DialogResult = DialogResult.OK
        End If

        ' The page of the licence there is: a licence from the customer account (on the new server) on Account, one
        ' from a licence key (or a key already typed in) on Online licence. A computer with nothing yet opens on
        ' Account, the simplest way to licence it.
        Dim d0 = LicenceService.Data
        segKind.SelectedIndex = If(LicenceService.IsOffline, TabOffline,
                                If(d0.OL_Server = LicenceServer.Crm AndAlso _showAccount, TabAccount,
                                If(LicenceService.HasOnlineActivation OrElse d0.OL_LicenceCode <> "" OrElse Not _showAccount, TabOnline, TabAccount)))
        AddHandler segKind.SelectedIndexChanged, Sub() SwitchKind()

        ' Service shortcut kept from the previous version: Shift + right-click on the header
        ' fills in a 12-month offline code for this computer.
        AddHandler Header.MouseDown, Sub(s, e)
                                         If e.Button = MouseButtons.Right AndAlso (ModifierKeys And Keys.Shift) = Keys.Shift AndAlso LicenceService.IsOffline Then
                                             txtCode.Text = LicenceService.GenerateServiceCode()
                                         End If
                                     End Sub
    End Sub

#Region "Layout"

    Private Sub BuildAccount()
        Dim intro = Ui.Label("licence.accountIntro", muted:=True)
        intro.MaximumSize = New Size(580, 0)
        intro.Margin = New Padding(0, 0, 0, 12)
        pageAccount.Controls.Add(intro)

        lblAccount.AutoSize = True
        lblAccount.MaximumSize = New Size(580, 0)
        lblAccount.Margin = New Padding(0, 0, 0, 10)
        lblAccount.Font = Fonts.Strong
        pageAccount.Controls.Add(lblAccount)

        ' Once licensed from the account: who and where it is licensed for, and the licence key in use (to find the
        ' licence in the customer area)
        lblAccountLicence.AutoSize = True
        lblAccountLicence.MaximumSize = New Size(580, 0)
        lblAccountLicence.Margin = New Padding(0, 0, 0, 0)
        lblAccountLicence.Visible = False
        pageAccount.Controls.Add(lblAccountLicence)
        lblAccountKey.AutoSize = True
        lblAccountKey.Margin = New Padding(0, 8, 8, 0)
        LabelStyle.SetMuted(lblAccountKey)
        rowAccountKey.Controls.Add(lblAccountKey)
        Dim copyKey = ModernButton.Create("licence.copy", ButtonKind.Secondary, Glyphs.Copy)
        AddHandler copyKey.Click, Sub() If LicenceService.Data.OL_LicenceCode <> "" Then Clipboard.SetText(LicenceService.Data.OL_LicenceCode)
        rowAccountKey.Controls.Add(copyKey)
        rowAccountKey.Visible = False
        pageAccount.Controls.Add(rowAccountKey)

        ' Customer and address (each shown only when there is more than one to choose from)
        rowCustomer = Ui.Stack("licence.account.customer", cboCustomer)
        rowAddress = Ui.Stack("licence.account.address", cboAddress)
        pnlChoice.Controls.Add(rowCustomer)
        pnlChoice.Controls.Add(rowAddress)
        SetupLink(lblAddressHint, "licence.account.cantFindAddress")
        lblAddressHint.Margin = New Padding(0, 0, 0, 16)
        pnlChoice.Controls.Add(lblAddressHint)
        pnlChoice.Visible = False
        pageAccount.Controls.Add(pnlChoice)
        AddHandler cboCustomer.SelectedIndexChanged, Sub()
                                                         If _fillingChoice Then Return
                                                         FillAddresses()
                                                         ShowChoiceMessage()
                                                         UpdateAccountButtons()
                                                     End Sub
        AddHandler cboAddress.SelectedIndexChanged, Sub()
                                                        If _fillingChoice Then Return
                                                        ShowChoiceMessage()
                                                        UpdateAccountButtons()
                                                    End Sub

        Dim buttons = Ui.Row()
        For Each b In {btnSignIn, btnCancelSignIn, btnLicenceThis, btnRelicence, btnDeactivateAccount}
            b.Margin = New Padding(0, 0, 8, 0)
            buttons.Controls.Add(b)
        Next
        buttons.Controls.Add(btnSignOut)
        pageAccount.Controls.Add(buttons)

        ' No "create an account" here: a new account can't licence anything until it is linked to a
        ' customer with a licence, which is done with an invite (accepted in the browser).
        SetupLink(lblNoAccount, "licence.account.noAccount")
        lblNoAccount.Margin = New Padding(0, 4, 0, 0)
        pageAccount.Controls.Add(lblNoAccount)

        AddHandler btnSignIn.Click, Async Sub() Await SignInAsync()
        AddHandler btnCancelSignIn.Click, Sub() _signInCts?.Cancel()
        AddHandler btnLicenceThis.Click, Async Sub()
                                             If AccountLicenceService.Current Is Nothing Then Return
                                             ' The list first if it isn't there yet (then licensed straight away if there's nothing to choose)
                                             If _customers Is Nothing Then Await LoadCustomersAsync(autoActivate:=True) Else Await LicenceAccountAsync()
                                         End Sub
        AddHandler btnSignOut.Click, Async Sub() Await SignOutAccountAsync()
        ' The same as Deactivate on the Online page: it deactivates on the server the licence is on (the new one).
        AddHandler btnDeactivateAccount.Click, Async Sub() Await DeactivateOnlineAsync()
        AddHandler btnRelicence.Click, Async Sub() Await RelicenceAccountAsync()
    End Sub

    ''' <summary>A small muted text whose company name links to the website (in every language).</summary>
    Private Shared Sub SetupLink(l As LinkLabel, key As String)
        l.AutoSize = True
        l.MaximumSize = New Size(580, 0)
        l.Font = Fonts.Small
        l.BackColor = Color.Transparent
        LabelStyle.SetMuted(l)
        Dim setText As Action = Sub()
                                    Dim text = Loc.T(key)
                                    l.Text = text
                                    Dim i = text.LastIndexOf(CompanyName, StringComparison.Ordinal)
                                    l.LinkArea = If(i >= 0, New LinkArea(i, CompanyName.Length), New LinkArea(0, 0))
                                End Sub
        setText()
        Loc.OnChange(l, setText)
        AddHandler l.LinkClicked, Sub() AppHost.OpenUrl(WebsiteUrl)
    End Sub

    Private Sub BuildOnline()
        Dim intro = Ui.Label("licence.onlineIntro", muted:=True)
        intro.MaximumSize = New Size(580, 0)
        pageOnline.Controls.Add(intro)
        txtEmail.Width = 420
        pageOnline.Controls.Add(Ui.Stack("licence.email", txtEmail))
        Dim row = Ui.Row()
        txtKey.Width = 420
        row.Controls.Add(Ui.Stack("licence.key", txtKey))
        Dim paste = ModernButton.Create("licence.paste", ButtonKind.Secondary, Glyphs.Copy)
        paste.Margin = New Padding(0, 22, 0, 0)
        AddHandler paste.Click, Sub() If Clipboard.ContainsText() Then txtKey.Text = Clipboard.GetText().Trim()
        row.Controls.Add(paste)
        pageOnline.Controls.Add(row)

        lblLicensedTo.AutoSize = True
        lblLicensedTo.Margin = New Padding(0, 0, 0, 8)
        LabelStyle.SetMuted(lblLicensedTo)
        pageOnline.Controls.Add(lblLicensedTo)

        Dim buttons = Ui.Row()
        btnActivate.Margin = New Padding(0, 0, 8, 0)
        btnCheck.Margin = New Padding(0, 0, 8, 0)
        buttons.Controls.Add(btnActivate)
        buttons.Controls.Add(btnCheck)
        buttons.Controls.Add(btnDeactivateOnline)
        pageOnline.Controls.Add(buttons)

        AddHandler btnActivate.Click, Async Sub() Await ActivateOnlineAsync()
        AddHandler btnCheck.Click, Async Sub() Await CheckOnlineAsync()
        AddHandler btnDeactivateOnline.Click, Async Sub() Await DeactivateOnlineAsync()
        AddHandler txtEmail.Box.TextChanged, Sub() UpdateOnlineButtons()
        AddHandler txtKey.Box.TextChanged, Sub() UpdateOnlineButtons()
    End Sub

    Private Sub BuildOffline()
        Dim intro = Ui.Label("licence.offlineIntro", muted:=True)
        intro.MaximumSize = New Size(580, 0)
        pageOffline.Controls.Add(intro)

        Dim serialRow = Ui.Row()
        Dim serialStack = Ui.Column()
        serialStack.Controls.Add(Ui.Label("licence.serial", muted:=True))
        lblSerial.AutoSize = True
        lblSerial.Font = Fonts.Section
        serialStack.Controls.Add(lblSerial)
        serialRow.Controls.Add(serialStack)
        Dim copy = ModernButton.Create("licence.copy", ButtonKind.Secondary, Glyphs.Copy)
        copy.Margin = New Padding(16, 14, 0, 0)
        AddHandler copy.Click, Sub() Clipboard.SetText(lblSerial.Text)
        serialRow.Controls.Add(copy)
        pageOffline.Controls.Add(serialRow)

        Dim codeRow = Ui.Row()
        txtCode.Width = 300
        txtCode.Box.MaxLength = 16
        txtCode.Box.CharacterCasing = CharacterCasing.Upper
        codeRow.Controls.Add(Ui.Stack("licence.code", txtCode))
        Dim paste = ModernButton.Create("licence.paste", ButtonKind.Secondary, Glyphs.Copy)
        paste.Margin = New Padding(0, 22, 8, 0)
        AddHandler paste.Click, Sub() If Clipboard.ContainsText() Then txtCode.Text = Clipboard.GetText().Trim()
        codeRow.Controls.Add(paste)
        btnActivateOffline.Margin = New Padding(0, 22, 0, 0)
        codeRow.Controls.Add(btnActivateOffline)
        pageOffline.Controls.Add(codeRow)

        lblOfflineExpiry.AutoSize = True
        lblOfflineExpiry.Margin = New Padding(0, 0, 0, 8)
        LabelStyle.SetMuted(lblOfflineExpiry)
        pageOffline.Controls.Add(lblOfflineExpiry)

        Dim buttons = Ui.Row()
        btnDeactivateOffline.Margin = New Padding(0, 0, 8, 0)
        buttons.Controls.Add(btnDeactivateOffline)
        buttons.Controls.Add(btnTrial)
        pageOffline.Controls.Add(buttons)

        AddHandler txtCode.Box.TextChanged, Sub() btnActivateOffline.Enabled = Not _busy AndAlso txtCode.Text.Trim().Length = 16
        AddHandler btnActivateOffline.Click, Sub() ActivateOffline()
        AddHandler btnDeactivateOffline.Click, Sub() DeactivateOffline()
        AddHandler btnTrial.Click, Sub() StartTrial()
    End Sub

#End Region

#Region "Start"

    Protected Overrides Async Sub OnShown(e As EventArgs)
        MyBase.OnShown(e)
        ' The saved customer sign-in, if any (quick: doesn't go online), for "Signed in as ..." on the Account page.
        If AccountLicenceService.Current Is Nothing Then Await AccountLicenceService.RestoreAsync()
        Dim d = LicenceService.Data
        txtEmail.Text = d.OL_Email
        txtKey.Text = d.OL_LicenceCode
        ShowPage()

        If Not LicenceService.HostnameMatches Then
            ' Copied file or renamed computer: activate again here (this used to lock the window
            ' with only Quit available, so even a renamed computer needed support to recover)
            LicenceService.ResetForThisComputer()
            ShowPage()
            If LicenceService.IsOffline Then RefreshOffline(fromStart:=False)    ' shows the new serial number
            SetMessage("licence.otherComputer", ToastKind.Error)
            SetCanRun(False)
            UpdateOnlineButtons()
            Return
        End If

        If LicenceService.IsOffline Then
            RefreshOffline(fromStart:=_mode = LicenceDialogMode.StartUp)
        ElseIf LicenceService.HasOnlineActivation Then
            Await CheckOnlineAsync(fromStart:=_mode = LicenceDialogMode.StartUp)
        Else
            SetMessage(NotActivatedKey(), ToastKind.Info)
            SetCanRun(False)
        End If
        ShowAccount()
        UpdateOnlineButtons()
        ' Signed in but not licensed (e.g. signed in before, or the licence was deactivated): show what can be chosen.
        If AccountLicenceService.Current IsNot Nothing AndAlso Not LicenceService.IsOffline AndAlso
           Not LicenceService.HasOnlineActivation AndAlso segKind.SelectedIndex = TabAccount Then
            Await LoadCustomersAsync(autoActivate:=False)
        End If
    End Sub

    Private Sub SwitchKind()
        Dim offline = segKind.SelectedIndex = TabOffline
        ' Account <-> Online keeps the licence mode (both are online licences); only Offline changes it.
        If offline <> LicenceService.IsOffline Then LicenceService.SwitchMode(offline)
        SetMessage("", ToastKind.Info)
        ShowPage()
        If offline Then
            RefreshOffline(fromStart:=False)
        Else
            SetMessage(NotActivatedKey(), ToastKind.Info)
            SetCanRun(False)
        End If
        UpdateOnlineButtons()
    End Sub

    Private Function NotActivatedKey() As String
        Return If(segKind.SelectedIndex = TabAccount, "licence.account.notActivated", "licence.notActivated")
    End Function

    Private Sub ShowPage()
        Dim tab = segKind.SelectedIndex
        pageAccount.Visible = tab = TabAccount
        pageOnline.Visible = tab = TabOnline
        pageOffline.Visible = tab = TabOffline
        ' The kind can only be changed while nothing is activated (as before).
        segKind.Enabled = Not (LicenceService.HasOnlineActivation OrElse LicenceService.Data.Act_Registered)
    End Sub

#End Region

#Region "Online"

    Private Function ReadKey(ByRef key As Guid) As Boolean
        If Guid.TryParse(txtKey.Text.Trim(), key) Then Return True
        SetMessage("licence.keyFormat", ToastKind.Error)
        Return False
    End Function

    Private Async Function ActivateOnlineAsync() As Task
        Dim key As Guid
        If Not ReadKey(key) Then Return
        SetBusy(True, "licence.connecting")
        Try
            Dim r = Await LicenceApiClient.ActivateAsync(txtEmail.Text.Trim(), key)
            Await ApplyActivationAsync(txtEmail.Text.Trim(), txtKey.Text.Trim(), key, r, LicenceServer.ThomsonCloud)
        Catch ex As LicenceServerUnavailableException
            SetMessage("licence.serverUnavailable", ToastKind.Error)
        Finally
            SetBusy(False)
            ShowPage()
        End Try
    End Function

    ''' <summary>
    ''' Saves an activation the server has just made (with a licence key or through an account) and
    ''' shows the result. An activation that can't be used (already expired, or the licence file
    ''' can't be written) is given back to the server so the licence isn't used up. `server` is the licence server
    ''' it was made on (LicenceServer), saved with it so it is always checked and deactivated there.
    ''' </summary>
    Private Async Function ApplyActivationAsync(email As String, keyText As String, key As Guid, r As ActivationStatus, server As String,
                                                Optional accountCustomer As String = "", Optional accountAddress As String = "") As Task
        Dim days = LicenceService.DaysUntil(r.Termination)
        If r.LicenceStatus = LicenceStatusType.Activated AndAlso (LicenceService.NoExpiry(r.Termination) OrElse days >= 0) Then
            If LicenceService.SaveOnlineActivation(email, keyText, r, server, accountCustomer, accountAddress) Then
                ShowMarketing(r.MarketingMessage)
                ReportValid()
            Else
                SetMessage("licence.writeFailed", ToastKind.Error)
                Try
                    Await LicenceApiClient.DeactivateAsync(key, r.ActivationToken, server)
                Catch ex As LicenceServerUnavailableException
                End Try
                LicenceService.Data.OL_ActivationClientToken = ""
            End If
        ElseIf r.LicenceStatus = LicenceStatusType.Activated Then
            SetMessageText(Loc.F("licence.expiredOn", r.Termination.ToShortDateString()), ToastKind.Error)
            Try
                Await LicenceApiClient.DeactivateAsync(key, r.ActivationToken, server)
            Catch ex As LicenceServerUnavailableException
            End Try
            SetCanRun(False)
        Else
            SetMessageText(StatusText(r), ToastKind.Error)
            SetCanRun(False)
        End If
    End Function

    Private Async Function CheckOnlineAsync(Optional fromStart As Boolean = False) As Task
        Dim d = LicenceService.Data
        Dim key As Guid, token As Guid
        If Not Guid.TryParse(d.OL_LicenceCode, key) OrElse Not Guid.TryParse(d.OL_ActivationClientToken, token) Then
            SetMessage("licence.keyFormat", ToastKind.Error)
            SetCanRun(False)
            Return
        End If
        SetBusy(True, "licence.checking")
        Try
            Dim r = Await LicenceApiClient.CheckAsync(key, token)
            If r.LicenceStatus = LicenceStatusType.Valid OrElse r.LicenceStatus = LicenceStatusType.Activated Then
                d.OL_LastCheckDate = Date.Now
                d.OL_LicencedTo = r.LicencedTo
                d.OL_ExpiryDate = r.Termination
                d.OL_PhoneHomeDays = r.NextCheckRequiredDays
                If Not LicenceService.Save() Then SetMessage("licence.writeFailed", ToastKind.Warning)
                _accountLicenceInvalid = False
                ShowMarketing(r.MarketingMessage)
                ReportValid()
                ' At start-up the window closes as soon as the licence is found to be valid (an
                ' expiry within a month is shown on the licence chip in the top bar instead).
                If fromStart AndAlso r.MarketingMessage = "" Then DialogResult = DialogResult.OK
            ElseIf LicenceServer.OfCurrentLicence = LicenceServer.Crm Then
                ' A licence from the customer account (expired, deactivated...): say why, and offer Licence again
                ' (activating it again with the saved key, below, on the old server, can't work).
                _accountLicenceInvalid = True
                If r.LicenceStatus = LicenceStatusType.Expired Then
                    Dim expiry = If(LicenceService.NoExpiry(r.Termination), d.OL_ExpiryDate, r.Termination)
                    SetMessageText(Loc.F("licence.account.expired", expiry.ToShortDateString()), ToastKind.Error)
                Else
                    SetMessageText(Loc.F("licence.account.noLongerValid", StatusText(r)), ToastKind.Error)
                End If
                SetCanRun(False)
            Else
                ' Not valid any more - try to activate again with the saved details (as before).
                SetBusy(False)
                Await ActivateOnlineAsync()
            End If
        Catch ex As LicenceServerUnavailableException
            Dim left = LicenceService.OfflineGraceDaysLeft
            If left > 1 Then
                SetMessageText(Loc.F("licence.graceDays", left), ToastKind.Warning)
                SetCanRun(True)
            ElseIf left = 1 Then
                SetMessage("licence.graceLastDay", ToastKind.Warning)
                SetCanRun(True)
            Else
                SetMessage("licence.serverUnavailable", ToastKind.Error)
                SetCanRun(False)
            End If
        Finally
            SetBusy(False)
            ShowPage()
            UpdateOnlineButtons()
        End Try
    End Function

    Private Async Function DeactivateOnlineAsync() As Task
        If Not Ask.YesNoWarning(Me, "licence.confirmDeactivateOnline") Then Return
        Dim d = LicenceService.Data
        Dim key As Guid, token As Guid
        If Not Guid.TryParse(d.OL_LicenceCode, key) OrElse Not Guid.TryParse(d.OL_ActivationClientToken, token) Then Return
        SetBusy(True, "licence.connecting")
        Try
            Dim r = Await LicenceApiClient.DeactivateAsync(key, token)
            If r.LicenceStatus = LicenceStatusType.Invalid Then
                SetMessageText(StatusText(r), ToastKind.Error)
            Else
                d.OL_ActivationClientToken = ""
                d.OL_Registered = False
                SetMessage(If(LicenceService.Save(), "licence.deactivated", "licence.deactivatedNotSaved"), ToastKind.Success)
                SetCanRun(False)
                MustCloseProgram()
            End If
        Catch ex As LicenceServerUnavailableException
            SetMessage("licence.deactivateNeedsInternet", ToastKind.Error)
        Finally
            SetBusy(False)
            ShowPage()
            UpdateOnlineButtons()
        End Try
    End Function

    ''' <summary>Shows the "valid until" message or the expiry warning. Returns True when close to expiry.</summary>
    Private Function ReportValid() As Boolean
        Dim d = LicenceService.Data
        Dim days = LicenceService.DaysUntil(d.OL_ExpiryDate)
        lblLicensedTo.Text = If(d.OL_LicencedTo = "", "", Loc.F("licence.licensedTo", d.OL_LicencedTo))
        SetCanRun(True)
        If LicenceService.NoExpiry(d.OL_ExpiryDate) Then
            SetMessage("licence.validNoExpiry", ToastKind.Success)
            Return False
        End If
        If days <= LicenceService.WarnDaysBeforeExpiry Then
            SetMessageText(ExpiryWarning(days, d.OL_ExpiryDate), ToastKind.Warning)
            Return True
        End If
        SetMessageText(Loc.F("licence.validUntil", d.OL_ExpiryDate.ToShortDateString()), ToastKind.Success)
        Return False
    End Function

    Private Sub UpdateOnlineButtons()
        Dim d = LicenceService.Data
        Dim sameAsSaved = txtKey.Text.Trim() = d.OL_LicenceCode AndAlso txtEmail.Text.Trim() = d.OL_Email
        Dim active = LicenceService.HasOnlineActivation
        btnActivate.Visible = Not (active AndAlso sameAsSaved)
        btnCheck.Visible = active AndAlso sameAsSaved
        btnDeactivateOnline.Visible = active
        btnActivate.Enabled = Not _busy AndAlso txtEmail.Text.Trim() <> "" AndAlso txtKey.Text.Trim() <> "" AndAlso LicenceService.HostnameMatches
        btnCheck.Enabled = Not _busy
        btnDeactivateOnline.Enabled = Not _busy
        UpdateAccountButtons()
    End Sub

    Private Shared Function StatusText(r As ActivationStatus) As String
        Dim name = Loc.T("licence.status." & r.LicenceStatus.ToString().ToLowerInvariant())
        Return If(r.Message = "", name, name & ": " & r.Message)
    End Function

    Private Sub ShowMarketing(text As String)
        LicenceService.MarketingMessage = If(text, "").Trim()
        lblMarketing.Text = LicenceService.MarketingMessage
    End Sub

#End Region

#Region "Account"

    ''' <summary>Signs in through the web browser, then licenses this computer from the account.</summary>
    Private Async Function SignInAsync() As Task
        Dim session As AccountSession = Nothing
        _signInCts = New Threading.CancellationTokenSource()
        SetBusy(True, "licence.account.waiting")
        Try
            session = Await AccountLicenceService.SignInAsync(_signInCts.Token)
        Catch ex As OperationCanceledException
            SetMessage("licence.account.cancelled", ToastKind.Info)
        Catch ex As AccountSignInException
            Log.Warn("Account sign-in: " & ex.Message)
            SetMessage("licence.account.failed", ToastKind.Error)
        Catch ex As Exception
            Log.Error("Account sign-in", ex)
            SetMessage("licence.account.failed", ToastKind.Error)
        Finally
            Dim cts = _signInCts
            _signInCts = Nothing
            cts.Dispose()
            SetBusy(False)
            ShowPage()
            ShowAccount()
        End Try
        If session IsNot Nothing Then Await LoadCustomersAsync(autoActivate:=True)
    End Function

    ''' <summary>
    ''' Fetches the account's customers and addresses and shows the choice. With autoActivate, and nothing to choose
    ''' (one customer with a free licence, at most one address, and a licence there), the computer is licensed
    ''' straight away, as the page promises.
    ''' </summary>
    Private Async Function LoadCustomersAsync(autoActivate As Boolean) As Task
        _customers = Nothing
        Dim activateNow = False
        SetBusy(True, "licence.connecting")
        Try
            Dim found = Await AccountLicenceService.GetCustomersAsync(Threading.CancellationToken.None)
            If Not found.Linked Then
                SetMessage("licence.account.notLinked", ToastKind.Error)
                SetCanRun(False)
            ElseIf Not found.Customers.Any(Function(c) c.HasLicence) Then
                SetMessage("licence.account.noLicence", ToastKind.Error)
                SetCanRun(False)
            Else
                _customers = found
                FillCustomers()
                Dim address = SelectedAddress()
                activateNow = autoActivate AndAlso cboCustomer.Items.Count <= 1 AndAlso cboAddress.Items.Count <= 1 AndAlso
                              (address Is Nothing OrElse address.HasLicence)
                Log.Info($"Account licence: {cboCustomer.Items.Count} customer(s) with a free licence, {cboAddress.Items.Count} address(es) for " &
                         $"'{TryCast(cboCustomer.SelectedItem, AccountCustomer)?.Name}': " & If(activateNow, "nothing to choose, licensing straight away", "asking"))
                If Not activateNow Then ShowChoiceMessage()
            End If
        Catch ex As AccountSignInExpiredException
            SetMessage("licence.account.signInAgain", ToastKind.Warning)
            SetCanRun(False)
        Catch ex As LicenceServerUnavailableException
            SetMessage("licence.serverUnavailable", ToastKind.Error)
        Catch ex As AccountSignInException
            SetMessage("licence.account.failed", ToastKind.Error)
        Catch ex As Exception
            Log.Error("Account customers", ex)
            SetMessage("licence.account.failed", ToastKind.Error)
        Finally
            SetBusy(False)
            ShowPage()
            ShowAccount()
        End Try
        If activateNow Then Await LicenceAccountAsync()
    End Function

    ''' <summary>The customers with a free licence, the remembered one (or the first) chosen.</summary>
    Private Sub FillCustomers()
        Dim remembered = If(AccountLicenceService.Current?.CustomerId, "")
        _fillingChoice = True
        Try
            cboCustomer.Items.Clear()
            For Each c In _customers.Customers.Where(Function(x) x.HasLicence)
                cboCustomer.Items.Add(c)
            Next
            Dim i = cboCustomer.Items.Cast(Of AccountCustomer)().ToList().FindIndex(Function(c) c.Id = remembered)
            cboCustomer.SelectedIndex = If(i >= 0, i, If(cboCustomer.Items.Count > 0, 0, -1))
        Finally
            _fillingChoice = False
        End Try
        FillAddresses()
    End Sub

    ''' <summary>
    ''' The chosen customer's addresses (primary first), those where no licence can be activated marked. Chosen: the
    ''' remembered one, else the primary address if a licence can be used there, else the first where one can.
    ''' </summary>
    Private Sub FillAddresses()
        Dim customer = TryCast(cboCustomer.SelectedItem, AccountCustomer)
        Dim remembered = If(AccountLicenceService.Current?.CustomerAddressId, "")
        _fillingChoice = True
        Try
            cboAddress.Items.Clear()
            If customer Is Nothing Then Return
            Dim ordered = customer.Addresses.OrderByDescending(Function(a) a.IsPrimary).ToList()
            For Each a In ordered
                cboAddress.Items.Add(New AddressItem(a))
            Next
            Dim i = ordered.FindIndex(Function(a) a.Id = remembered)
            If i < 0 Then i = ordered.FindIndex(Function(a) a.HasLicence)
            cboAddress.SelectedIndex = If(i >= 0, i, If(ordered.Count > 0, 0, -1))
        Finally
            _fillingChoice = False
        End Try
    End Sub

    Private Function SelectedAddress() As AccountAddress
        Return TryCast(cboAddress.SelectedItem, AddressItem)?.Address
    End Function

    ''' <summary>What to do next, or why the chosen address can't be licensed.</summary>
    Private Sub ShowChoiceMessage()
        Dim address = SelectedAddress()
        If address IsNot Nothing AndAlso Not address.HasLicence Then
            SetMessage("licence.account.noLicenceForAddress", ToastKind.Error)
        ElseIf cboCustomer.Items.Count > 1 OrElse cboAddress.Items.Count > 1 Then
            SetMessage("licence.account.choose", ToastKind.Info)
        Else
            SetMessage("licence.account.ready", ToastKind.Info)
        End If
    End Sub

    ''' <summary>Activates a free licence here for the chosen customer and address (the server picks the licence).</summary>
    Private Async Function LicenceAccountAsync() As Task
        Dim customer = TryCast(cboCustomer.SelectedItem, AccountCustomer)
        If customer Is Nothing Then Return
        Dim chosenAddress = SelectedAddress()
        Dim addressId = If(chosenAddress?.Id, "")
        SetBusy(True, "licence.connecting")
        Try
            Dim r = Await AccountLicenceService.LicenceThisComputerAsync(customer.Id, addressId, Threading.CancellationToken.None)
            Select Case r.Outcome
                Case AccountLicenceOutcome.Activated
                    ' Pre-selected next time.
                    AccountLicenceService.RememberChoice(customer.Id, addressId)
                    _customers = Nothing
                    ' Fill in the Online page too, so the licence key the account used can be seen there.
                    txtEmail.Text = r.Email
                    txtKey.Text = r.LicenceKey.ToString()
                    Await ApplyActivationAsync(r.Email, r.LicenceKey.ToString(), r.LicenceKey, r.Status, LicenceServer.Crm,
                                               customer.Name, If(chosenAddress?.ToString(), ""))
                Case AccountLicenceOutcome.NoLicenceAvailable
                    SetMessage("licence.account.noLicence", ToastKind.Error)
                    SetCanRun(False)
                Case AccountLicenceOutcome.NoLicenceForAddress
                    SetMessage("licence.account.noLicenceForAddress", ToastKind.Error)
                    SetCanRun(False)
                Case AccountLicenceOutcome.NotLinked
                    SetMessage("licence.account.notLinked", ToastKind.Error)
                    SetCanRun(False)
                Case AccountLicenceOutcome.SignInExpired
                    Await AccountLicenceService.SignOutAsync()
                    SetMessage("licence.account.signInAgain", ToastKind.Warning)
                    SetCanRun(False)
            End Select
        Catch ex As AccountSignInExpiredException
            ' The saved sign-in can't be used any more (already forgotten): Sign in is offered again.
            SetMessage("licence.account.signInAgain", ToastKind.Warning)
            SetCanRun(False)
        Catch ex As LicenceServerUnavailableException
            SetMessage("licence.serverUnavailable", ToastKind.Error)
        Catch ex As AccountSignInException
            ' The licence server refused (e.g. a customer or address not on the account): already logged.
            SetMessage("licence.account.failed", ToastKind.Error)
        Catch ex As Exception
            Log.Error("Account licence", ex)
            SetMessage("licence.account.failed", ToastKind.Error)
        Finally
            SetBusy(False)
            ShowPage()
            ShowAccount()
        End Try
    End Function

    ''' <summary>
    ''' Licence again, for an account licence the server says is no longer valid: deactivates it (so it doesn't keep a
    ''' place on the licence), forgets it here, then licenses the computer as the first time: signing in if needed,
    ''' and the customer and address chosen (only if there is a choice; the last ones are pre-selected).
    ''' </summary>
    Private Async Function RelicenceAccountAsync() As Task
        Dim d = LicenceService.Data
        Dim key As Guid, token As Guid
        Dim cleared = False
        SetBusy(True, "licence.connecting")
        Try
            If Guid.TryParse(d.OL_LicenceCode, key) AndAlso Guid.TryParse(d.OL_ActivationClientToken, token) Then
                ' Whatever the server answers (it may already have no such activation), this one is finished with.
                Await LicenceApiClient.DeactivateAsync(key, token)
            End If
            d.OL_ActivationClientToken = ""
            d.OL_Registered = False
            If Not LicenceService.Save() Then SetMessage("licence.writeFailed", ToastKind.Warning)
            _accountLicenceInvalid = False
            cleared = True
            Log.Info("Account licence: licence " & d.OL_LicenceCode & " given up to licence again")
        Catch ex As LicenceServerUnavailableException
            ' Can't reach the server: nothing is changed (licensing again needs it too).
            SetMessage("licence.serverUnavailable", ToastKind.Error)
        Finally
            SetBusy(False)
            ShowPage()
            ShowAccount()
        End Try
        If Not cleared Then Return
        If AccountLicenceService.Current Is Nothing Then
            Await SignInAsync()              ' then the customers, as the first time
        Else
            Await LoadCustomersAsync(autoActivate:=True)
        End If
    End Function

    ''' <summary>Signs out (removes the saved sign-in). A licence already activated on this computer stays activated.</summary>
    Private Async Function SignOutAccountAsync() As Task
        _customers = Nothing
        SetBusy(True)
        Try
            Await AccountLicenceService.SignOutAsync()
        Finally
            SetBusy(False)
            ShowPage()
            ShowAccount()
        End Try
        If Not LicenceService.HasOnlineActivation Then SetMessage("licence.account.signedOut", ToastKind.Info)
    End Function

    Private Sub ShowAccount()
        Dim s = AccountLicenceService.Current
        If s Is Nothing Then
            lblAccount.Text = ""
        ElseIf s.LinkedTo <> "" Then
            lblAccount.Text = Loc.F("licence.account.signedInAsFor", s.Email, s.LinkedTo)
        Else
            lblAccount.Text = Loc.F("licence.account.signedInAs", s.Email)
        End If
        lblAccount.Visible = lblAccount.Text <> ""
        Dim key = LicenceService.Data.OL_LicenceCode
        Dim accountLicence = LicenceService.HasOnlineActivation AndAlso LicenceServer.OfCurrentLicence = LicenceServer.Crm
        Dim showKey = accountLicence AndAlso key <> ""
        rowAccountKey.Visible = showKey
        lblAccountKey.Text = If(showKey, Loc.F("licence.account.licenceKey", key), "")
        Dim d = LicenceService.Data
        Dim lines As New List(Of String)
        If accountLicence AndAlso d.OL_AccountCustomer <> "" Then lines.Add(Loc.F("licence.account.licensedCustomer", d.OL_AccountCustomer))
        If accountLicence AndAlso d.OL_AccountAddress <> "" Then lines.Add(Loc.F("licence.account.licensedAddress", d.OL_AccountAddress))
        lblAccountLicence.Text = String.Join(Environment.NewLine, lines)
        lblAccountLicence.Visible = lines.Count > 0
        UpdateAccountButtons()
    End Sub

    Private Sub UpdateAccountButtons()
        Dim signedIn = AccountLicenceService.Current IsNot Nothing
        Dim signingIn = _signInCts IsNot Nothing
        btnSignIn.Visible = Not signedIn AndAlso Not signingIn
        lblNoAccount.Visible = Not signedIn
        btnCancelSignIn.Visible = signingIn
        btnLicenceThis.Visible = signedIn AndAlso Not LicenceService.HasOnlineActivation
        btnSignOut.Visible = signedIn
        ' A licence from the account on this computer (whether still signed in or not): Deactivate while it is valid,
        ' Licence again once the server says it isn't
        Dim accountLicence = LicenceService.HasOnlineActivation AndAlso LicenceServer.OfCurrentLicence = LicenceServer.Crm
        btnDeactivateAccount.Visible = accountLicence AndAlso Not _accountLicenceInvalid
        btnRelicence.Visible = accountLicence AndAlso _accountLicenceInvalid
        btnDeactivateAccount.Enabled = Not _busy
        btnRelicence.Enabled = Not _busy AndAlso LicenceService.HostnameMatches
        If rowCustomer Is Nothing Then Return     ' still being built
        ' The choice, while signed in without a licence and once the customers are known
        Dim choosing = signedIn AndAlso _customers IsNot Nothing AndAlso Not LicenceService.HasOnlineActivation
        Dim address = SelectedAddress()
        ' Worked out first and never read back from the controls: Visible reads False while the parent is hidden.
        Dim showCustomer = choosing AndAlso cboCustomer.Items.Count > 1
        Dim showAddress = choosing AndAlso cboAddress.Items.Count > 1
        Dim showHint = showAddress OrElse (choosing AndAlso address IsNot Nothing AndAlso Not address.HasLicence)
        rowCustomer.Visible = showCustomer
        rowAddress.Visible = showAddress
        lblAddressHint.Visible = showHint
        pnlChoice.Visible = showCustomer OrElse showAddress OrElse showHint
        cboCustomer.Enabled = Not _busy
        cboAddress.Enabled = Not _busy

        btnSignIn.Enabled = Not _busy AndAlso LicenceService.HostnameMatches
        btnCancelSignIn.Enabled = True
        ' Not for an address where no licence can be activated (the message says why)
        btnLicenceThis.Enabled = Not _busy AndAlso LicenceService.HostnameMatches AndAlso
                                 (Not choosing OrElse address Is Nothing OrElse address.HasLicence)
        btnSignOut.Enabled = Not _busy
    End Sub

#End Region

#Region "Offline"

    Private Sub RefreshOffline(fromStart As Boolean)
        Dim d = LicenceService.Data
        lblSerial.Text = LicenceService.OfflineSerial()
        Dim expiry = LicenceService.ExpiryFromCode(d.Act_ActivationCode)
        lblOfflineExpiry.Text = If(expiry.HasValue, Loc.F("licence.expiryDate", expiry.Value.ToShortDateString()), "")
        btnDeactivateOffline.Visible = d.Act_Registered
        btnTrial.Visible = Not d.Act_Registered AndAlso _mode = LicenceDialogMode.StartUp

        If d.Act_Registered AndAlso Not LicenceService.OfflineCodeIsValid() Then
            d.Act_Registered = False
            LicenceService.Save()
        End If
        If d.Act_Registered AndAlso expiry.HasValue Then
            Dim days = LicenceService.DaysUntil(expiry.Value)
            If days < 0 Then
                d.Act_Registered = False
                LicenceService.Save()
                RefreshOffline(False)
                SetMessageText(Loc.F("licence.offlineExpired", expiry.Value.ToShortDateString()), ToastKind.Error)
                SetCanRun(False)
                Return
            End If
            SetCanRun(True)
            If days <= LicenceService.WarnDaysBeforeExpiry Then
                SetMessageText(ExpiryWarning(days, expiry.Value), ToastKind.Warning)
            Else
                SetMessageText(Loc.F("licence.validUntil", expiry.Value.ToShortDateString()), ToastKind.Success)
            End If
            If fromStart Then DialogResult = DialogResult.OK
        Else
            If Not fromStart OrElse lblMessage.Text = "" Then SetMessage("licence.offlineNotActivated", ToastKind.Info)
            SetCanRun(False)
        End If
        ShowPage()
    End Sub

    Private Sub ActivateOffline()
        Dim expiry As Date
        Select Case LicenceService.ActivateOffline(txtCode.Text, expiry)
            Case LicenceService.OfflineResult.WrongCode
                SetMessage("licence.wrongCode", ToastKind.Error)
            Case LicenceService.OfflineResult.Expired
                SetMessageText(Loc.F("licence.codeOutdated", expiry.ToShortDateString()), ToastKind.Error)
            Case LicenceService.OfflineResult.SaveFailed
                SetMessage("licence.writeFailed", ToastKind.Error)
            Case LicenceService.OfflineResult.Activated
                txtCode.Text = ""
                RefreshOffline(fromStart:=False)
                SetMessageText(Loc.F("licence.offlineActivated", expiry.ToShortDateString()), ToastKind.Success)
        End Select
    End Sub

    Private Sub DeactivateOffline()
        If Not Ask.YesNoWarning(Me, "licence.confirmDeactivateOffline") Then Return
        Dim code = LicenceService.DeactivateOffline()
        If code Is Nothing Then
            SetMessage("licence.writeFailed", ToastKind.Error)
            Return
        End If
        RefreshOffline(fromStart:=False)
        SetMessageText(Loc.F("licence.deactivationCode", code), ToastKind.Warning)
        SetCanRun(False)
        MustCloseProgram()
    End Sub

    Private Sub StartTrial()
        Dim left = LicenceService.UseTrial()
        If left > 0 Then
            Ask.Info(Me, "licence.trialDaysLeft", left)
            _canRun = True
            DialogResult = DialogResult.OK
        Else
            Ask.Error(Me, "licence.trialExpired")
        End If
    End Sub

#End Region

#Region "Helpers"

    Private Shared Function ExpiryWarning(days As Integer, expiry As Date) As String
        If days = 0 Then Return Loc.F("licence.expiresTomorrow", expiry.ToShortDateString())
        Return Loc.F("licence.expiresIn", days + 1, expiry.ToShortDateString())
    End Function

    Private Sub SetMessage(key As String, kind As ToastKind)
        SetMessageText(If(key = "", "", Loc.T(key)), kind)
    End Sub

    Private Sub SetMessageText(text As String, kind As ToastKind)
        Dim p = ThemeManager.Current
        lblMessage.Text = text
        lblMessage.ForeColor = If(kind = ToastKind.Error, p.Danger, If(kind = ToastKind.Warning, p.Warning, If(kind = ToastKind.Success, p.Success, p.Ink)))
    End Sub

    Private Sub SetBusy(busy As Boolean, Optional key As String = "")
        _busy = busy
        UseWaitCursor = busy
        If busy AndAlso key <> "" Then SetMessage(key, ToastKind.Info)
        segKind.Enabled = Not busy
        txtEmail.Enabled = Not busy
        txtKey.Enabled = Not busy
        btnContinue.Enabled = Not busy AndAlso (_canRun OrElse _mode = LicenceDialogMode.Info)
        UpdateOnlineButtons()
    End Sub

    Private Sub SetCanRun(value As Boolean)
        _canRun = value
        btnContinue.Enabled = (value OrElse _mode = LicenceDialogMode.Info) AndAlso Not _busy
        If _mode = LicenceDialogMode.StartUp Then AcceptButton = If(value, btnContinue, Nothing)
    End Sub

    ''' <summary>After deactivating from Help > Licence the program closes with this window (as before).</summary>
    Private _closeProgram As Boolean

    Private Sub MustCloseProgram()
        If _mode <> LicenceDialogMode.Info Then Return
        _closeProgram = True
        lblMarketing.Text = Loc.T("licence.willClose")
    End Sub

    Protected Overrides Sub OnFormClosed(e As FormClosedEventArgs)
        MyBase.OnFormClosed(e)
        If _closeProgram Then
            Dim main = AppHost.MainWindow
            If main IsNot Nothing AndAlso Not main.IsDisposed Then main.BeginInvoke(Sub() main.Close())
        End If
    End Sub

    Private Sub Lock(locked As Boolean)
        pageAccount.Enabled = Not locked
        pageOnline.Enabled = Not locked
        pageOffline.Enabled = Not locked
        segKind.Enabled = Not locked
    End Sub

    Protected Overrides Sub OnFormClosing(e As FormClosingEventArgs)
        If _busy AndAlso e.CloseReason = CloseReason.UserClosing Then
            ' Waiting for the browser sign-in: closing stops waiting (the window can then be closed).
            _signInCts?.Cancel()
            e.Cancel = True
            Return
        End If
        If _mode = LicenceDialogMode.StartUp Then
            ' Quit always closes the program. The window's X counts as Continue when the program may run.
            If _quit OrElse Not _canRun Then
                DialogResult = DialogResult.Cancel
            Else
                DialogResult = DialogResult.OK
            End If
        End If
        MyBase.OnFormClosing(e)
    End Sub

#End Region

End Class
