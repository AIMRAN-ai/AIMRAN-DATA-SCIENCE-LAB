using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using AIMRAN_Data_Science_Lab.Models.Auth;
using AIMRAN_Data_Science_Lab.Services.Auth;
using AimranDataScienceLab.Engine.Data;
using Microsoft.Data.Sqlite;

namespace AIMRAN_Data_Science_Lab.Services.Local;

public interface IAccountManagement
{
    bool NeedsSetup();
    void PrepareSetup();
    Task<string?> UpdateAsync(string? email, string password, string? replacement);
    IReadOnlyList<AimranUser> Members();
    Task<string?> AssignAsync(Guid id, string role, string password);
}

// Lifetime is one Blazor circuit / MAUI WebView. Never share the signed-in principal.
internal sealed class LocalAuthService(SqliteConnectionFactory db, IJwtTokenService jwt)
    : IAuthService, IAccountManagement
{
    private const string Invalid = "Sign-in failed. Check your details or wait before retrying.";
    private const string Columns = "user_id, username, password_hash, email, role, is_locked, failed_login_attempts, locked_until, created_at, last_login_at";
    private static readonly SemaphoreSlim HashSlots = new(2);
    private static readonly Lazy<string> Dummy = new(() => BCrypt.Net.BCrypt.HashPassword(Guid.NewGuid().ToString(), 12));
    private AimranUser? _user;
    private DateTime _expires;
    private string? _token;
    private string SetupPath => db.DatabasePath + ".setup";
    public AuthMode Mode => AuthMode.Local;
    public event Action? AuthStateChanged;

    private static async Task<T> HashWork<T>(Func<T> work, CancellationToken ct)
    {
        if (!await HashSlots.WaitAsync(TimeSpan.FromSeconds(5), ct))
            throw new InvalidOperationException("Authentication is busy.");
        try { return await Task.Run(work, ct); }
        finally { HashSlots.Release(); }
    }

    private static bool ValidEmail(string? email) => string.IsNullOrWhiteSpace(email) ||
        (email.Length<=254 && System.Net.Mail.MailAddress.TryCreate(email,out var addr) && addr.Address==email);
    private static bool Strong(string? value) => !string.IsNullOrWhiteSpace(value) &&
        value.Length>=15 && Encoding.UTF8.GetByteCount(value)<=72 && !value.Contains('\0');
    private static bool Locked(AimranUser user) => user.IsLocked && (user.LockedUntil is null || user.LockedUntil>DateTime.UtcNow);

    private readonly record struct Db(SqliteConnection Connection, SqliteTransaction? Transaction)
    {
        public static implicit operator Db(SqliteConnection c) => new(c, null);
        public static implicit operator Db(SqliteTransaction tx) => new(tx.Connection!, tx);
        public SqliteCommand CreateCommand()
        {
            var cmd=Connection.CreateCommand();
            cmd.Transaction=Transaction;
            return cmd;
        }
    }
    private static SqliteCommand Query(Db c, string sql, params object?[] args)
    {
        var cmd=c.CreateCommand();
        cmd.CommandText=sql;
        for(var i=0;i<args.Length;i++)cmd.Parameters.AddWithValue("$p"+i,args[i]??DBNull.Value);
        return cmd;
    }
    private static int Write(Db c,string sql,params object?[] args)
    {
        using var cmd=Query(c,sql,args);
        return cmd.ExecuteNonQuery();
    }
    private static AimranUser? Find(Db c, string key, bool byId=false)
    {
        using var cmd=Query(c,"SELECT "+Columns+" FROM users WHERE "+(byId?"user_id=$p0":"username=$p0"),key);
        using var reader=cmd.ExecuteReader();
        return reader.Read()?ReadUser(reader):null;
    }
    private static bool NoAdmin(Db c)
    {
        using var cmd=Query(c,"SELECT COUNT(*) FROM users WHERE role=$p0 COLLATE NOCASE",AimranRoles.Admin);
        return Convert.ToInt64(cmd.ExecuteScalar())==0;
    }

    public bool NeedsSetup(){using var c=db.CreateConnection();return NoAdmin(c);}
    public void PrepareSetup()
    {
        if(!NeedsSetup()||File.Exists(SetupPath))return;
        try
        {
            using var f=new FileStream(SetupPath,FileMode.CreateNew,FileAccess.Write,FileShare.None);
            f.Write(Encoding.ASCII.GetBytes(Convert.ToHexString(RandomNumberGenerator.GetBytes(24))));
        }
        catch(IOException) when(File.Exists(SetupPath)) {}
    }
    private bool SetupMatches(string? value)
    {
        if(value?.Length!=48||!File.Exists(SetupPath))return false;
        return CryptographicOperations.FixedTimeEquals(File.ReadAllBytes(SetupPath),Encoding.ASCII.GetBytes(value));
    }

    public async Task<AuthResult> RegisterAsync(RegisterRequest request,CancellationToken ct=default)
    {
        var name=request.Username?.Trim()??"";
        if(!Regex.IsMatch(name,@"\A[a-zA-Z0-9][a-zA-Z0-9_.-]{2,39}\z"))
            return AuthResult.Failure("Use 3–40 letters, numbers, dots, dashes or underscores.");
        if(!Strong(request.Password))return AuthResult.Failure("Use at least 15 characters and no more than 72 UTF-8 bytes.");
        if(!ValidEmail(request.Email))return AuthResult.Failure("Check your email address.");
        var setup=request.Role==AimranRoles.Admin;
        if(request.Role!=AimranRoles.Viewer && (!setup||!SetupMatches(request.SetupCode)))
            return AuthResult.Failure("Administrator setup requires a valid local setup code.");
        var hash=await HashWork(()=>BCrypt.Net.BCrypt.HashPassword(request.Password,12),ct);
        using var c=db.CreateConnection();
        using var tx=c.BeginTransaction();
        if(setup&&(!NoAdmin(tx)||!SetupMatches(request.SetupCode)))return AuthResult.Failure("Administrator setup is unavailable.");
        using var exists=Query(tx,"SELECT COUNT(*) FROM users WHERE username=$p0 COLLATE NOCASE",name);
        if(Convert.ToInt64(exists.ExecuteScalar())>0)return AuthResult.Failure("Choose a different username.");
        var user=new AimranUser {Username=name,PasswordHash=hash,Email=request.Email?.Trim(),Role=request.Role};
        Write(tx,"INSERT INTO users(user_id,username,password_hash,email,role,created_at) VALUES ($p0,$p1,$p2,$p3,$p4,$p5)",
            user.UserId.ToString(),name,hash,user.Email,user.Role,user.CreatedAt.ToString("O"));
        LogAudit(tx,user.UserId,"Register",user.Role);
        tx.Commit();
        if(setup)try { File.Delete(SetupPath); } catch(IOException) {} catch(UnauthorizedAccessException) {}
        return SignIn(user);
    }

    public async Task<AuthResult> LoginAsync(LoginRequest request,CancellationToken ct=default)
    {
        if(string.IsNullOrEmpty(request.Password)||request.Password.Length>1024 || request.Username?.Length>128)
            return AuthResult.Failure(Invalid);
        using var c=db.CreateConnection();
        var user=Find(c,request.Username?.Trim()??"");
        if(!await VerifyAsync(user,request.Password,ct))return AuthResult.Failure(Invalid);
        using var tx=c.BeginTransaction();
        var current=Find(tx,user!.UserId.ToString(),true);
        if(current is null||Locked(current)||current.PasswordHash!=user.PasswordHash)return AuthResult.Failure(Invalid);
        var now=DateTime.UtcNow;
        Write(tx,"UPDATE users SET failed_login_attempts=0,is_locked=0,locked_until=NULL,last_login_at=$p0 WHERE user_id=$p1",
            now.ToString("O"),user.UserId.ToString());
        LogAudit(tx,user.UserId,"LoginSuccess",null);
        tx.Commit();
        return SignIn(current with{ LastLoginAt=now,FailedLoginAttempts=0,IsLocked=false,LockedUntil=null });
    }

    private async Task<bool> VerifyAsync(AimranUser? user,string password,CancellationToken ct)
    {
        if(string.IsNullOrEmpty(password)||password.Contains('\0')||Encoding.UTF8.GetByteCount(password)>72)return false;
        var valid=await HashWork(()=>BCrypt.Net.BCrypt.Verify(password,user?.PasswordHash??Dummy.Value),ct);
        if(user is null||Locked(user))return false;
        if(valid)return true;
        using var c=db.CreateConnection();
        using var tx=c.BeginTransaction();
        var now=DateTime.UtcNow;
        var current=Find(tx,user.UserId.ToString(),true);
        if(current is null||Locked(current))return false;
        var attempts=current.IsLocked?1:current.FailedLoginAttempts+1;
        Write(tx,"UPDATE users SET failed_login_attempts=$p0,is_locked=$p1,locked_until=$p2 WHERE user_id=$p3",
            attempts,attempts>=5?1:0,attempts>=5?now.AddMinutes(15).ToString("O"):null,user.UserId.ToString());
        LogAudit(tx,user.UserId,"LoginFailed",null);
        tx.Commit();
        return false;
    }

    private AuthResult SignIn(AimranUser user)
    {
        _token=jwt.GenerateToken(user);
        _user=user;
        _expires=DateTime.UtcNow.AddHours(8);
        AuthStateChanged?.Invoke();
        return AuthResult.Success(_token,user with{ PasswordHash="" });
    }

    public Task LogoutAsync(CancellationToken ct=default)
    {
        var id=_user?.UserId;
        _user=null;_token=null;
        AuthStateChanged?.Invoke();
        if(id.HasValue){using var c=db.CreateConnection();LogAudit(c,id,"Logout",null);}
        return Task.CompletedTask;
    }
    private AimranUser? Current()
    {
        if(_user is not {} user || _expires<=DateTime.UtcNow)return null;
        using var c=db.CreateConnection();
        var row=Find(c,user.UserId.ToString(),true);
        if(row is null||Locked(row)||row.PasswordHash!=user.PasswordHash||row.Role!=user.Role)
        {
            _user=null;
            _token=null;
            return null;
        }
        return row;
    }
    public Task<AimranUser?> GetCurrentUserAsync(CancellationToken ct=default) =>
        Task.FromResult(Current() is {} u?u with{PasswordHash=""}:null);
    public Task<bool> IsInRoleAsync(string role,CancellationToken ct=default) => Task.FromResult(Current()?.Role==role);
    public Task<AimranUser?> ValidateTokenAsync(string token,CancellationToken ct=default) =>
        token==_token && jwt.ValidateToken(token)!=null?GetCurrentUserAsync(ct):Task.FromResult<AimranUser?>(null);

    public async Task<string?> UpdateAsync(string? email,string password,string? replacement)
    {
        if(!ValidEmail(email))return "Check your email address.";
        if(!string.IsNullOrEmpty(replacement)&&!Strong(replacement))return "Use at least 15 characters and at most 72 UTF-8 bytes.";
        var actor=Current();
        if(actor is null||!await VerifyAsync(actor,password,default))return Invalid;
        var hash=string.IsNullOrEmpty(replacement)?actor.PasswordHash:await HashWork(()=>BCrypt.Net.BCrypt.HashPassword(replacement,12),default);
        using var c=db.CreateConnection();
        using var tx=c.BeginTransaction();
        if(_user?.UserId!=actor.UserId||Write(tx,"UPDATE users SET email=$p0,password_hash=$p1 WHERE user_id=$p2 AND password_hash=$p3 AND is_locked=0 AND role=$p4",
            email?.Trim(),hash,actor.UserId.ToString(),actor.PasswordHash,actor.Role)!=1)return Invalid;
        LogAudit(tx,actor.UserId,"ProfileUpdated",null);
        tx.Commit();
        SignIn(actor with{Email=email?.Trim(),PasswordHash=hash});
        return null;
    }

    public IReadOnlyList<AimranUser> Members()
    {
        if(Current()?.Role!=AimranRoles.Admin)throw new UnauthorizedAccessException();
        using var c=db.CreateConnection();
        using var cmd=Query(c,"SELECT "+Columns+" FROM users ORDER BY username COLLATE NOCASE");
        using var reader=cmd.ExecuteReader();
        var users=new List<AimranUser>();
        while(reader.Read())users.Add(ReadUser(reader) with {PasswordHash=""});
        return users;
    }
    public async Task<string?> AssignAsync(Guid id,string role,string password)
    {
        var actor=Current();
        if(actor?.Role!=AimranRoles.Admin||actor.UserId==id||!AimranRoles.All.Contains(role))return "Access denied.";
        if(!await VerifyAsync(actor,password,default))return Invalid;
        using var c=db.CreateConnection();
        using var tx=c.BeginTransaction();
        var current=Find(tx,actor.UserId.ToString(),true);
        if(_user?.UserId!=actor.UserId||current?.Role!=AimranRoles.Admin||Locked(current)||current.PasswordHash!=actor.PasswordHash)return "Access denied.";
        if(Write(tx,"UPDATE users SET role=$p0 WHERE user_id=$p1 AND role<>$p0",role,id.ToString())!=1)return "Choose a different role or refresh the list.";
        LogAudit(tx,actor.UserId,"RoleChanged",id+" "+role);
        tx.Commit();
        return null;
    }
    private static AimranUser ReadUser(Microsoft.Data.Sqlite.SqliteDataReader reader) =>
        new()
        {
            UserId = Guid.Parse(reader.GetString(0)),
            Username = reader.GetString(1),
            PasswordHash = reader.GetString(2),
            Email = reader.IsDBNull(3) ? null : reader.GetString(3),
            Role = reader.GetString(4),
            IsLocked = reader.GetInt32(5) != 0,
            FailedLoginAttempts = reader.GetInt32(6),
            LockedUntil = reader.IsDBNull(7) ? null : DateTime.Parse(reader.GetString(7)),
            CreatedAt = DateTime.Parse(reader.GetString(8)),
            LastLoginAt = reader.IsDBNull(9) ? null : DateTime.Parse(reader.GetString(9))
        };

    private static void LogAudit(
        Db conn,
        Guid? userId,
        string action,
        string? detail)
    {
        using var cmd = conn.CreateCommand();
        cmd.CommandText = """
            INSERT INTO security_audit_logs (id, user_id, action, detail, timestamp)
            VALUES ($id, $uid, $a, $d, $t);
            """;
        cmd.Parameters.AddWithValue("$id", Guid.NewGuid().ToString());
        cmd.Parameters.AddWithValue("$uid", (object?)userId?.ToString() ?? DBNull.Value);
        cmd.Parameters.AddWithValue("$a", action);
        cmd.Parameters.AddWithValue("$d", (object?)detail ?? DBNull.Value);
        cmd.Parameters.AddWithValue("$t", DateTime.UtcNow.ToString("O"));
        cmd.ExecuteNonQuery();
    }
}
