Option Strict On

Imports System.IO
Imports System.Net.Http
Imports System.Net.Http.Headers
Imports System.Text.Json
Imports System.Text.Json.Nodes
Imports System.Threading
Imports Microsoft.Identity.Client
Imports Microsoft.Identity.Client.Extensions.Msal

' ====================================================================================================
'   AccountLicenceService.vb - licensing by signing in to a Thomson Software Solutions account
'
'   The third way to licence the program (with the online licence key and the offline activation
'   code): the user signs in with their customer account (Entra External ID, the TSS Customers
'   tenant, the same accounts as the customer area of the CRM) and the licensing API finds a free
'   licence for this product on that account and activates it for this computer.
'
'   The result is an ordinary online activation (licence key + activation token) on the new licence
'   server (LicenceServer.Crm), saved and checked there exactly like one made with a licence key, so
'   the start-up check, the background check, the grace days and Deactivate all work unchanged.
'
'   Sign-in: MSAL (Microsoft.Identity.Client) as a public client - no secret - in the web browser,
'   with the reply sent back to http://localhost. The sign-in is saved in Account.cache in the settings
'   folder, encrypted for the Windows user (Microsoft.Identity.Client.Extensions.Msal, DPAPI), so the
'   customer stays signed in between starts (Microsoft's refresh token: 90 days, renewed each use).
'
'   The account's customers and addresses come from GET /desktop/v1/customers; the customer chooses (only
'   when there is a choice) and POST /desktop/v1/licence/activate activates a free licence there. The choice
'   is remembered (Account.json) and pre-selected next time. A licence that stops being valid is reported in
'   the licence window as any other; the customer licenses the computer again there.
' ====================================================================================================

''' <summary>
''' The signed-in customer account. Tokens are never kept here: MSAL keeps them (Account.cache) and gives a fresh
''' one when asked (GetTokenAsync).
''' </summary>
Public Class AccountSession
    Public Property Email As String = ""
    Public Property DisplayName As String = ""
    ''' <summary>The practice, group or organisation the account is linked to ("" if none yet, or not known yet).</summary>
    Public Property LinkedTo As String = ""
    ''' <summary>MSAL's account, to get tokens for it without signing in again.</summary>
    Friend Property Account As IAccount
    ''' <summary>The customer this computer was last licensed for from this account ("" if none yet).</summary>
    Public Property CustomerId As String = ""
    ''' <summary>The address it was licensed for ("" if none yet, or the customer has no addresses).</summary>
    Public Property CustomerAddressId As String = ""
End Class

''' <summary>
''' Account.json, next to Account.cache: the signed-in customer's email and name, to show "Signed in as ..." after a
''' restart. (MSAL's saved account doesn't always have the email: TSS Customers sign-ins often have no username.)
''' Not secret: nothing in it can be used to sign in or to get a licence.
''' </summary>
Public Class AccountProfile
    ''' <summary>MSAL's id of the account (IAccount.HomeAccountId.Identifier), so the details belong to that sign-in.</summary>
    Public HomeAccountId As String = ""
    Public Email As String = ""
    Public DisplayName As String = ""
    ''' <summary>What the account is linked to (a customer, group or organisation), for "Signed in as ... (name)".</summary>
    Public LinkedTo As String = ""
    ''' <summary>The customer and address last chosen (AccountSession), to choose them again without asking.</summary>
    Public CustomerId As String = ""
    Public CustomerAddressId As String = ""
End Class

Public Enum AccountLicenceOutcome
    ''' <summary>A licence was activated for this computer (see Status, LicenceKey).</summary>
    Activated
    ''' <summary>The customer has no free licence for this product.</summary>
    NoLicenceAvailable
    ''' <summary>The customer has free licences for this product, but only for its other addresses.</summary>
    NoLicenceForAddress
    ''' <summary>The account has signed up but isn't linked to a practice yet.</summary>
    NotLinked
    ''' <summary>The sign-in has expired: sign in again.</summary>
    SignInExpired
End Enum

''' <summary>One of a customer's addresses (GET /desktop/v1/customers).</summary>
Public Class AccountAddress
    Public Property Id As String = ""
    Public Property Label As String = ""
    Public Property AddressLine1 As String = ""
    Public Property City As String = ""
    Public Property Postcode As String = ""
    Public Property IsPrimary As Boolean
    ''' <summary>The whole address on one line (label, lines, city, postcode...).</summary>
    Public Property Text As String = ""
    ''' <summary>A licence for the program could be activated at this address (one for it, or one for no address).</summary>
    Public Property HasLicence As Boolean

    Public Overrides Function ToString() As String
        Return If(Text <> "", Text, If(Label <> "", Label, AddressLine1))
    End Function
End Class

''' <summary>A customer the signed-in account may licence for (GET /desktop/v1/customers).</summary>
Public Class AccountCustomer
    Public Property Id As String = ""
    Public Property Name As String = ""
    ''' <summary>A licence for the program could be activated for this customer (at some address).</summary>
    Public Property HasLicence As Boolean
    Public Property Addresses As New List(Of AccountAddress)

    Public Overrides Function ToString() As String
        Return Name
    End Function
End Class

''' <summary>The answer of GET /desktop/v1/customers.</summary>
Public Class AccountCustomers
    ''' <summary>False: the account isn't linked to any customer yet (or is switched off).</summary>
    Public Property Linked As Boolean
    ''' <summary>What the account is linked to (a customer, group or organisation), "" if none.</summary>
    Public Property LinkedTo As String = ""
    Public Property Customers As New List(Of AccountCustomer)
End Class

Public Class AccountLicenceResult
    Public Property Outcome As AccountLicenceOutcome
    Public Property LicenceKey As Guid
    ''' <summary>The e-mail address the licence is registered to (saved with the activation).</summary>
    Public Property Email As String = ""
    ''' <summary>The address the licence is for now ("" if none: the customer has no addresses).</summary>
    Public Property CustomerAddressId As String = ""
    ''' <summary>What the licence server's ActivateLicence returns (activation token, expiry, phone-home days...).</summary>
    Public Property Status As New ActivationStatus
End Class

''' <summary>Sign-in failed (refused, the browser could not be opened, an unexpected reply...).</summary>
Public Class AccountSignInException
    Inherits Exception
    Public Sub New(message As String, Optional inner As Exception = Nothing)
        MyBase.New(message, inner)
    End Sub
End Class

''' <summary>
''' The saved sign-in can't be used any more (not used for 90 days, password changed, account switched off...), or
''' there is none: the customer has to sign in again. It has already been forgotten (Current is Nothing).
''' </summary>
Public Class AccountSignInExpiredException
    Inherits Exception
    Public Sub New(Optional inner As Exception = Nothing)
        MyBase.New("Sign in again", inner)
    End Sub
End Class

Public NotInheritable Class AccountLicenceService
    Private Sub New()
    End Sub

#Region "Sign-in settings"

    ' The customer accounts: the TSS Customers external tenant (Entra External ID), the same accounts as the
    ' customer area of the CRM. None of these is a secret: a desktop program can't keep one, and doesn't need to.

    ''' <summary>The TSS Customers tenant.</summary>
    Friend Const TenantId As String = "0d97fc75-e1c5-4bdd-9650-2148fcb60ae7"

    ''' <summary>Where customers sign in (the tenant's sign-in pages, with its branding).</summary>
    Friend Const Authority As String = "https://tsscustomers.ciamlogin.com/" & TenantId & "/"

    ''' <summary>
    ''' The "TSS Desktop Software" app registration in TSS Customers: this program (shared by all the desktop
    ''' programs; the product token says which one is asking). Its redirect URI is http://localhost.
    ''' </summary>
    Friend Const ClientId As String = "ca2eabd9-da56-4175-83aa-a5c195a3d214"

    ''' <summary>
    ''' The permission asked for: activating licences through the licensing API (the "TSS Licensing API" app
    ''' registration, whose ID is in the address). The access token is only good for that.
    ''' </summary>
    Friend Shared ReadOnly Scopes As String() = {"api://9289d243-02b5-44a0-a104-0570b0a8a032/licence.activate"}

#End Region

#Region "Saved sign-in"

    Public Const ProfileFileName As String = "Account.json"

    Public Shared ReadOnly Property ProfileFilePath As String
        Get
            Return Path.Combine(AppSettings.SettingsFolder, ProfileFileName)
        End Get
    End Property

    ''' <summary>
    ''' Reads the saved sign-in and sets Current (Nothing if there is none). Doesn't go online, so it is quick enough
    ''' for start-up; whether the sign-in is still valid is only found out when a token is needed (GetTokenAsync).
    ''' </summary>
    Public Shared Async Function RestoreAsync() As Task
        Try
            Dim app = Await GetAppAsync().ConfigureAwait(False)
            Dim account = (Await app.GetAccountsAsync().ConfigureAwait(False)).FirstOrDefault()
            If account Is Nothing Then
                Current = Nothing
                Return
            End If
            Dim profile = ReadProfile()
            If profile IsNot Nothing AndAlso profile.HomeAccountId <> account.HomeAccountId?.Identifier Then profile = Nothing
            Current = New AccountSession With {
                .Account = account,
                .Email = If(profile?.Email, UsernameAsEmail(account)),
                .DisplayName = If(profile?.DisplayName, ""),
                .LinkedTo = If(profile?.LinkedTo, ""),
                .CustomerId = If(profile?.CustomerId, ""),
                .CustomerAddressId = If(profile?.CustomerAddressId, "")}
            Log.Info("Account sign-in: signed in as " & If(Current.Email = "", "(email not known)", Current.Email))
        Catch ex As Exception
            Log.Error("Account sign-in: could not read the saved sign-in", ex)
            Current = Nothing
        End Try
    End Function

    ''' <summary>MSAL's username when it is an email address, else "" (it reports "Missing from the token response").</summary>
    Private Shared Function UsernameAsEmail(account As IAccount) As String
        Dim name = If(account.Username, "")
        Return If(name.Contains("@"c) AndAlso Not name.Contains(" "c), name, "")
    End Function

    Private Shared Function ReadProfile() As AccountProfile
        Try
            If Not File.Exists(ProfileFilePath) Then Return Nothing
            Return SettingsJson.Read(Of AccountProfile)(File.ReadAllText(ProfileFilePath))
        Catch ex As Exception
            Log.Warn("Account sign-in: " & ProfileFileName & " ignored: " & ex.Message)
            Return Nothing
        End Try
    End Function

    ''' <summary>
    ''' Remembers the customer and address this computer was licensed for, so they are pre-selected in the licence
    ''' window next time. Forgotten on sign-out.
    ''' </summary>
    Public Shared Sub RememberChoice(customerId As String, customerAddressId As String)
        Dim session = Current
        If session Is Nothing Then Return
        session.CustomerId = If(customerId, "")
        session.CustomerAddressId = If(customerAddressId, "")
        WriteProfile(session)
    End Sub

    ''' <summary>Saves the signed-in customer's details (after signing in) and the remembered choice.</summary>
    Private Shared Sub WriteProfile(session As AccountSession)
        Try
            Dim profile As New AccountProfile With {
                .HomeAccountId = If(session.Account?.HomeAccountId?.Identifier, ""),
                .Email = session.Email,
                .DisplayName = session.DisplayName,
                .LinkedTo = session.LinkedTo,
                .CustomerId = session.CustomerId,
                .CustomerAddressId = session.CustomerAddressId}
            SettingsJson.WriteFileSafely(ProfileFilePath, SettingsJson.Write(profile))
        Catch ex As Exception
            Log.Error("Account sign-in: could not save " & ProfileFileName, ex)
        End Try
    End Sub

#End Region

#Region "MSAL set-up"

    ''' <summary>The saved sign-in, in the settings folder (encrypted for the Windows user).</summary>
    Public Const CacheFileName As String = "Account.cache"

    Public Shared ReadOnly Property CacheFilePath As String
        Get
            Return Path.Combine(AppSettings.SettingsFolder, CacheFileName)
        End Get
    End Property

    Private Shared _app As IPublicClientApplication
    Private Shared ReadOnly _appLock As New SemaphoreSlim(1, 1)

    ''' <summary>
    ''' The MSAL client, made the first time it is needed (not at start-up), with the saved sign-in attached.
    ''' If the saved sign-in can't be used (e.g. the file can't be decrypted), signing in still works, for this
    ''' run of the program only.
    ''' </summary>
    Private Shared Async Function GetAppAsync() As Task(Of IPublicClientApplication)
        If _app IsNot Nothing Then Return _app
        Await _appLock.WaitAsync().ConfigureAwait(False)
        Try
            If _app Is Nothing Then
                Dim app = PublicClientApplicationBuilder.Create(ClientId) _
                    .WithAuthority(Authority) _
                    .WithRedirectUri("http://localhost") _
                    .WithLogging(AddressOf MsalLog, Microsoft.Identity.Client.LogLevel.Warning, enablePiiLogging:=False, enableDefaultPlatformLogging:=False) _
                    .Build()
                Try
                    Dim storage = New StorageCreationPropertiesBuilder(CacheFileName, AppSettings.SettingsFolder).Build()
                    Dim helper = Await MsalCacheHelper.CreateAsync(storage).ConfigureAwait(False)
                    helper.RegisterCache(app.UserTokenCache)
                Catch ex As Exception
                    Log.Error("Account sign-in: the saved sign-in can't be used (signing in still works, until the program closes)", ex)
                End Try
                _app = app
            End If
            Return _app
        Finally
            _appLock.Release()
        End Try
    End Function

    ''' <summary>
    ''' MSAL's warnings and errors in the program's log (never personal details: PII logging is off). MSAL also sends
    ''' routine messages marked "Always" (cache housekeeping) whatever level is asked for: those are left out.
    ''' </summary>
    Private Shared Sub MsalLog(level As Microsoft.Identity.Client.LogLevel, message As String, containsPii As Boolean)
        If containsPii Then Return
        Select Case level
            Case Microsoft.Identity.Client.LogLevel.Error : Log.Error("MSAL: " & message)
            Case Microsoft.Identity.Client.LogLevel.Warning : Log.Warn("MSAL: " & message)
        End Select
    End Sub

#End Region

    ''' <summary>The account signed in during this run of the program (Nothing if none).</summary>
    Public Shared Property Current As AccountSession

    ''' <summary>
    ''' Signs in through the web browser (sign-in only: accounts are created from an invite), saves the sign-in and
    ''' sets Current. Waits until the customer has signed in in the browser, or until ct is cancelled (closing the
    ''' browser tab doesn't tell the program, so the licence window has Cancel). Throws OperationCanceledException
    ''' when cancelled and AccountSignInException when it fails.
    ''' </summary>
    Public Shared Async Function SignInAsync(ct As CancellationToken) As Task(Of AccountSession)
        Dim app = Await GetAppAsync().ConfigureAwait(False)
        Dim result As AuthenticationResult = Nothing
        Try
            result = Await app.AcquireTokenInteractive(Scopes) _
                .WithUseEmbeddedWebView(False) _
                .WithPrompt(Prompt.SelectAccount) _
                .WithSystemWebViewOptions(New SystemWebViewOptions With {
                    .HtmlMessageSuccess = BrowserPage(Loc.T("licence.account.browserDone")),
                    .HtmlMessageError = BrowserPage(Loc.T("licence.account.browserFailed"))}) _
                .ExecuteAsync(ct).ConfigureAwait(False)
        Catch ex As OperationCanceledException
            Throw
        Catch ex As MsalClientException When ex.ErrorCode = MsalError.AuthenticationCanceledError
            Throw New OperationCanceledException("Sign-in cancelled", ex)
        Catch ex As MsalException
            Log.Warn($"Account sign-in failed: {ex.ErrorCode}: {ex.Message}")
            Throw New AccountSignInException(ex.Message, ex)
        End Try

        ' The ID token's claims: email (optional claim on the app registration), name, or first and last names.
        Dim claim = Function(claimType As String) If(result.ClaimsPrincipal?.FindFirst(claimType)?.Value, "").Trim()
        Dim name = claim("name")
        If name = "" Then name = (claim("given_name") & " " & claim("family_name")).Trim()
        Dim email = claim("email")
        If email = "" Then email = UsernameAsEmail(result.Account)

        Dim session As New AccountSession With {.Account = result.Account, .Email = email, .DisplayName = name}
        ' Signing in again with the same account keeps the customer and address chosen before.
        Dim before = ReadProfile()
        If before IsNot Nothing AndAlso before.HomeAccountId = result.Account?.HomeAccountId?.Identifier Then
            session.LinkedTo = before.LinkedTo
            session.CustomerId = before.CustomerId
            session.CustomerAddressId = before.CustomerAddressId
        End If
        Current = session
        WriteProfile(session)
        Log.Info("Account sign-in: signed in as " & If(email = "", "(email not known)", email))
        Return session
    End Function

    ''' <summary>
    ''' An access token for the licensing API (/desktop/v1) for the signed-in account, without asking the customer:
    ''' MSAL gives the one it has while it is valid (about an hour), or gets a new one with the saved sign-in.
    ''' Throws AccountSignInExpiredException when the customer has to sign in again (the sign-in is then forgotten),
    ''' and LicenceServerUnavailableException when Microsoft can't be reached (so the grace days apply, as for the
    ''' licence server).
    ''' </summary>
    Friend Shared Async Function GetTokenAsync(ct As CancellationToken) As Task(Of String)
        Dim session = Current
        If session?.Account Is Nothing Then Throw New AccountSignInExpiredException()
        Dim app = Await GetAppAsync().ConfigureAwait(False)
        Dim mustSignIn As MsalUiRequiredException = Nothing
        Try
            Dim result = Await app.AcquireTokenSilent(Scopes, session.Account).ExecuteAsync(ct).ConfigureAwait(False)
            Return result.AccessToken
        Catch ex As OperationCanceledException
            Throw
        Catch ex As MsalUiRequiredException
            mustSignIn = ex     ' dealt with below (VB can't Await inside Catch)
        Catch ex As MsalException When IsNetworkProblem(ex)
            Log.Warn($"Account sign-in: Microsoft can't be reached ({ex.ErrorCode}: {ex.Message})")
            Throw New LicenceServerUnavailableException(ex)
        Catch ex As MsalException
            Log.Warn($"Account sign-in: token failed: {ex.ErrorCode}: {ex.Message}")
            Throw New AccountSignInException(ex.Message, ex)
        End Try

        ' The saved sign-in is no good any more: forget it, so the licence window offers Sign in again.
        Log.Info($"Account sign-in: has to sign in again ({mustSignIn.ErrorCode})")
        Await ForgetSignInAsync().ConfigureAwait(False)
        Throw New AccountSignInExpiredException(mustSignIn)
    End Function

    ''' <summary>No internet, a timeout or Microsoft's sign-in service down: not a problem with the sign-in itself.</summary>
    Private Shared Function IsNetworkProblem(ex As MsalException) As Boolean
        If TypeOf ex.InnerException Is Net.Http.HttpRequestException OrElse TypeOf ex.InnerException Is TimeoutException Then Return True
        If ex.ErrorCode = MsalError.ServiceNotAvailable OrElse ex.ErrorCode = MsalError.RequestTimeout Then Return True
        Dim service = TryCast(ex, MsalServiceException)
        Return service IsNot Nothing AndAlso (service.StatusCode = 0 OrElse service.StatusCode >= 500)
    End Function

    ''' <summary>Removes the saved sign-in (MSAL's account and Account.json) and clears Current.</summary>
    Private Shared Async Function ForgetSignInAsync() As Task
        Dim session = Current
        Current = Nothing
        Try
            If session?.Account IsNot Nothing Then
                Dim app = Await GetAppAsync().ConfigureAwait(False)
                Await app.RemoveAsync(session.Account).ConfigureAwait(False)
            End If
        Catch ex As Exception
            Log.Error("Account sign-in: could not remove the saved sign-in", ex)
        End Try
        Try
            If File.Exists(ProfileFilePath) Then File.Delete(ProfileFilePath)
        Catch ex As Exception
            Log.Error("Account sign-in: could not delete " & ProfileFileName, ex)
        End Try
    End Function

    ''' <summary>
    ''' The page the browser shows once the sign-in is finished. No braces anywhere (MSAL may put the error into the
    ''' error page with String.Format), so the style is in attributes, not a style sheet.
    ''' </summary>
    Private Shared Function BrowserPage(message As String) As String
        Dim enc = Function(t As String) Net.WebUtility.HtmlEncode(t)
        Return "<!DOCTYPE html><html><head><meta charset=""utf-8""><title>" & enc(AppHost.ProductTitle) & "</title></head>" &
               "<body style=""font-family: Segoe UI, sans-serif; margin: 15vh auto; max-width: 32em; text-align: center; color: #1f2937"">" &
               "<h1 style=""font-size: 1.4em; font-weight: 600"">" & enc(AppHost.ProductTitle) & "</h1>" &
               "<p style=""font-size: 1.1em"">" & enc(message) & "</p></body></html>"
    End Function

#Region "Licensing API (/desktop/v1)"

    Private Shared ReadOnly Http As New HttpClient With {.Timeout = TimeSpan.FromSeconds(30)}

    ''' <summary>
    ''' The customers the signed-in account may licence for, with their addresses and where a licence for this
    ''' program could be activated. Also sets Current.LinkedTo. Throws AccountSignInExpiredException (sign in again),
    ''' LicenceServerUnavailableException (server or Microsoft can't be reached) or AccountSignInException.
    ''' </summary>
    Public Shared Async Function GetCustomersAsync(ct As CancellationToken) As Task(Of AccountCustomers)
        Dim json = Await CallApiAsync(HttpMethod.Get, "/customers?productToken=" & Uri.EscapeDataString(LicenceService.ProductToken), Nothing, ct).ConfigureAwait(False)
        Dim result As New AccountCustomers With {.Linked = Bool(json, "linked"), .LinkedTo = Str(json, "linked_to")}
        For Each c In Items(json, "customers")
            Dim customer As New AccountCustomer With {.Id = Str(c, "id"), .Name = Str(c, "name"), .HasLicence = Bool(c, "has_licence")}
            For Each a In Items(c, "addresses")
                customer.Addresses.Add(New AccountAddress With {
                    .Id = Str(a, "id"), .Label = Str(a, "label"), .AddressLine1 = Str(a, "address_line_1"),
                    .City = Str(a, "city"), .Postcode = Str(a, "postcode"), .IsPrimary = Bool(a, "is_primary"),
                    .Text = Str(a, "text"), .HasLicence = Bool(a, "has_licence")})
            Next
            result.Customers.Add(customer)
        Next
        ' Saved with the sign-in, so "Signed in as ... (name)" shows without asking the server again
        Dim session = Current
        If session IsNot Nothing AndAlso session.LinkedTo <> result.LinkedTo Then
            session.LinkedTo = result.LinkedTo
            WriteProfile(session)
        End If
        Return result
    End Function

    ''' <summary>
    ''' Calls the licensing API on the new server with the signed-in account's token and returns its JSON answer.
    '''   no connection, a timeout, 5xx, or not JSON (a proxy or Wi-Fi sign-in page) -> LicenceServerUnavailableException
    '''   401 (the API doesn't accept the sign-in)  -> the sign-in is forgotten, AccountSignInExpiredException
    '''   any other error (400, 403...)              -> AccountSignInException with the API's message
    ''' </summary>
    Private Shared Async Function CallApiAsync(method As HttpMethod, pathAndQuery As String, body As String, ct As CancellationToken) As Task(Of JsonObject)
        Dim token = Await GetTokenAsync(ct).ConfigureAwait(False)
        Dim url = LicenceServer.DesktopApi & pathAndQuery
        Dim status As Integer
        Dim reply As String = ""
        Try
            Using req As New HttpRequestMessage(method, url)
                req.Headers.Authorization = New AuthenticationHeaderValue("Bearer", token)
                If body IsNot Nothing Then req.Content = New StringContent(body, Text.Encoding.UTF8, "application/json")
                Using resp = Await Http.SendAsync(req, ct).ConfigureAwait(False)
                    status = CInt(resp.StatusCode)
                    reply = Await resp.Content.ReadAsStringAsync(ct).ConfigureAwait(False)
                End Using
            End Using
        Catch ex As OperationCanceledException When ct.IsCancellationRequested
            Throw
        Catch ex As HttpRequestException
            Log.Warn($"Licensing API {method} {pathAndQuery}: {ex.Message}")
            Throw New LicenceServerUnavailableException(ex)
        Catch ex As TaskCanceledException
            Log.Warn($"Licensing API {method} {pathAndQuery}: timed out")
            Throw New LicenceServerUnavailableException(ex)
        End Try

        Dim json As JsonObject = Nothing
        Try
            json = TryCast(JsonNode.Parse(reply), JsonObject)
        Catch ex As JsonException
        End Try
        Dim message = Str(json, "error")

        If status = 401 Then
            Log.Warn($"Licensing API {method} {pathAndQuery}: 401 {message} - signing out")
            Await ForgetSignInAsync().ConfigureAwait(False)
            Throw New AccountSignInExpiredException()
        End If
        If status >= 500 OrElse json Is Nothing Then
            Log.Warn($"Licensing API {method} {pathAndQuery}: HTTP {status} {If(message <> "", message, "(not a JSON answer)")}")
            Throw New LicenceServerUnavailableException(New HttpRequestException($"HTTP {status}"))
        End If
        If status < 200 OrElse status >= 300 Then
            Log.Warn($"Licensing API {method} {pathAndQuery}: HTTP {status} {message}")
            Throw New AccountSignInException(If(message <> "", message, $"HTTP {status}"))
        End If
        Return json
    End Function

    ''' <summary>A property as text ("" if missing or null).</summary>
    Private Shared Function Str(o As JsonObject, name As String) As String
        Dim n As JsonNode = Nothing
        If o Is Nothing OrElse Not o.TryGetPropertyValue(name, n) OrElse n Is Nothing Then Return ""
        Return If(n.GetValueKind() = JsonValueKind.String, n.GetValue(Of String)(), n.ToJsonString())
    End Function

    Private Shared Function Bool(o As JsonObject, name As String) As Boolean
        Dim n As JsonNode = Nothing
        Return o IsNot Nothing AndAlso o.TryGetPropertyValue(name, n) AndAlso n IsNot Nothing AndAlso n.GetValueKind() = JsonValueKind.True
    End Function

    ''' <summary>The objects in an array property (none if missing).</summary>
    Private Shared Function Items(o As JsonObject, name As String) As IEnumerable(Of JsonObject)
        Dim n As JsonNode = Nothing
        If o Is Nothing OrElse Not o.TryGetPropertyValue(name, n) Then Return Enumerable.Empty(Of JsonObject)()
        Dim arr = TryCast(n, JsonArray)
        If arr Is Nothing Then Return Enumerable.Empty(Of JsonObject)()
        Return arr.OfType(Of JsonObject)()
    End Function

#End Region

    ''' <summary>
    ''' Activates a free licence for this program on this computer, for the customer and address chosen from
    ''' GetCustomersAsync (customerAddressId "" when the customer has no addresses). The server chooses the licence:
    ''' one for that address, else one for no address (which is then given that address). Throws
    ''' AccountSignInExpiredException, LicenceServerUnavailableException or AccountSignInException as GetCustomersAsync.
    ''' </summary>
    Public Shared Async Function LicenceThisComputerAsync(customerId As String, customerAddressId As String, ct As CancellationToken) As Task(Of AccountLicenceResult)
        Dim body As New JsonObject From {
            {"productToken", LicenceService.ProductToken},
            {"customerId", customerId},
            {"customerAddressId", If(String.IsNullOrEmpty(customerAddressId), Nothing, JsonValue.Create(customerAddressId))},
            {"computerName", Environment.MachineName}}
        Dim json = Await CallApiAsync(HttpMethod.Post, "/licence/activate", body.ToJsonString(), ct).ConfigureAwait(False)

        Dim outcome = Str(json, "outcome")
        Log.Info($"Account licence for customer {customerId}: {outcome}")
        Select Case outcome
            Case "activated"
                Dim key As Guid
                If Not Guid.TryParse(Str(json, "licence_token"), key) Then Throw New AccountSignInException("The licence server didn't send a licence key")
                Return New AccountLicenceResult With {
                    .Outcome = AccountLicenceOutcome.Activated,
                    .LicenceKey = key,
                    .Email = Str(json, "email"),
                    .CustomerAddressId = Str(json, "customer_address_id"),
                    .Status = ParseStatus(TryCast(json("status"), JsonObject))}
            Case "no_licence" : Return New AccountLicenceResult With {.Outcome = AccountLicenceOutcome.NoLicenceAvailable}
            Case "no_licence_for_address" : Return New AccountLicenceResult With {.Outcome = AccountLicenceOutcome.NoLicenceForAddress}
            Case "not_linked" : Return New AccountLicenceResult With {.Outcome = AccountLicenceOutcome.NotLinked}
            Case Else : Throw New AccountSignInException($"Unexpected answer from the licence server: '{outcome}'")
        End Select
    End Function

    ''' <summary>The "status" of an activation: the same fields as the licence server's ActivateLicence (SOAP) answer.</summary>
    Private Shared Function ParseStatus(o As JsonObject) As ActivationStatus
        Dim s As New ActivationStatus With {.Message = Str(o, "Message"), .LicencedTo = Str(o, "LicencedTo"),
                                            .MarketingMessage = Str(o, "MarketingMessage")}
        Dim status As LicenceStatusType
        If [Enum].TryParse(Str(o, "LicenceStatus"), True, status) Then s.LicenceStatus = status
        Dim g As Guid
        If Guid.TryParse(Str(o, "ActivationToken"), g) Then s.ActivationToken = g
        Dim d As Date
        If Date.TryParse(Str(o, "Termination"), Globalization.CultureInfo.InvariantCulture, Globalization.DateTimeStyles.RoundtripKind, d) Then s.Termination = d
        Dim n As Integer
        If Integer.TryParse(Str(o, "NextCheckRequiredDays"), Globalization.NumberStyles.Integer, Globalization.CultureInfo.InvariantCulture, n) Then s.NextCheckRequiredDays = n
        Return s
    End Function

    ''' <summary>
    ''' Signs out: removes the saved sign-in (MSAL's account in Account.cache, and Account.json), so the customer has
    ''' to sign in again. The licence on this computer stays activated and is still checked as usual. The browser may
    ''' still remember the Microsoft sign-in; Sign in asks which account to use, so another one can be chosen.
    ''' </summary>
    Public Shared Async Function SignOutAsync() As Task
        Dim email = Current?.Email
        Await ForgetSignInAsync().ConfigureAwait(False)
        Log.Info("Account sign-in: signed out" & If(String.IsNullOrEmpty(email), "", " (" & email & ")"))
    End Function
End Class
