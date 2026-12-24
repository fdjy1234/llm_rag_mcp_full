using System.Security.Cryptography;
using LlmRag.Core;
using LlmRag.Core.Advice;
using LlmRag.Core.Data;
using Microsoft.AspNetCore.Identity;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;

namespace LlmRag.Web.Accounts;

/// <summary>帳號操作被拒絕的原因，可直接顯示給使用者。</summary>
public class AccountException(string message) : Exception(message);

/// <summary>帳號、密碼與登入。每次異動都和系統事件一起存進資料庫。</summary>
public class UserService(IDbContextFactory<AppDbContext> dbFactory)
{
    public const int MinPasswordLength = 12;
    private const int MaxPasswordLength = 128;   // 太長的密碼會讓雜湊計算變成攻擊手段
    private const int MaxFailures = 5;
    private static readonly TimeSpan LockTime = TimeSpan.FromMinutes(15);

    public const UserRoles AllRoles = UserRoles.Handler | UserRoles.Supervisor | UserRoles.Auditor | UserRoles.ClauseManager | UserRoles.Admin;

    private static readonly PasswordHasher<AppUser> Hasher = new(Options.Create(new PasswordHasherOptions { IterationCount = 210_000 }));

    // 帳號不存在時也算一次雜湊，回應時間才不會洩漏哪些帳號存在
    private static readonly string DummyHash = Hasher.HashPassword(new AppUser(), Guid.NewGuid().ToString());

    public async Task<bool> AnyAsync()
    {
        await using var db = await dbFactory.CreateDbContextAsync();
        return await db.Users.AnyAsync();
    }

    /// <summary>建立第一個帳號，擁有全部角色；有登入功能之前的聊天紀錄歸給它。已有帳號時拒絕。</summary>
    public async Task<AppUser> SetupAsync(string login, string name, string password)
    {
        var user = NewUser(login, name, AllRoles);
        SetPassword(user, password);

        await using var db = await dbFactory.CreateDbContextAsync();
        await using var transaction = await db.Database.BeginTransactionAsync();
        await db.Database.ExecuteSqlRawAsync("""LOCK TABLE "Users" IN EXCLUSIVE MODE""");   // 兩個人同時送出時只有一個成功
        if (await db.Users.AnyAsync()) throw new AccountException("已經有帳號了，請直接登入。");
        db.Users.Add(user);
        db.SystemEvents.Add(ActorOf(user).Event("建立第一個帳號", user.Login, user.Roles.Label()));
        await db.SaveChangesAsync();
        await db.Conversations.Where(c => c.OwnerId == null).ExecuteUpdateAsync(s => s.SetProperty(c => c.OwnerId, user.Id));
        await transaction.CommitAsync();
        return user;
    }

    /// <summary>驗證帳號密碼。失敗時丟出 AccountException，不說明是帳號還是密碼錯。</summary>
    public async Task<AppUser> SignInAsync(string login, string password)
    {
        await using var db = await dbFactory.CreateDbContextAsync();
        var key = Normalize(login);
        var user = await db.Users.AsNoTracking().FirstOrDefaultAsync(u => u.Login == key);
        var valid = password.Length <= MaxPasswordLength
            && Hasher.VerifyHashedPassword(user ?? new AppUser(), user?.PasswordHash ?? DummyHash, password) != PasswordVerificationResult.Failed;
        var wrong = new AccountException("帳號或密碼不正確，或帳號已停用或暫時鎖定。");

        if (user is null || user.Disabled || user.LockedUntil > DateTime.UtcNow) throw wrong;
        if (!valid)
        {
            var row = db.Users.Where(u => u.Id == user.Id);
            await row.ExecuteUpdateAsync(s => s.SetProperty(u => u.FailedLogins, u => u.FailedLogins + 1));
            var until = DateTime.UtcNow + LockTime;
            if (await row.Where(u => u.FailedLogins >= MaxFailures)
                .ExecuteUpdateAsync(s => s.SetProperty(u => u.LockedUntil, until).SetProperty(u => u.FailedLogins, 0)) > 0)
            {
                db.SystemEvents.Add(ActorOf(user).Event("帳號鎖定", user.Login, $"密碼連續錯誤 {MaxFailures} 次，鎖定 {LockTime.TotalMinutes} 分鐘"));
                await db.SaveChangesAsync();
            }
            throw wrong;
        }

        await db.Users.Where(u => u.Id == user.Id)
            .ExecuteUpdateAsync(s => s.SetProperty(u => u.FailedLogins, 0).SetProperty(u => u.LockedUntil, (DateTime?)null));
        db.SystemEvents.Add(ActorOf(user).Event("登入", user.Login));
        await db.SaveChangesAsync();
        return user;
    }

    /// <summary>帳號仍可使用，而且 cookie 發出後沒有換過密碼或停用過時，回傳帳號；否則為 null。</summary>
    public async Task<AppUser?> GetActiveAsync(Guid id, Guid stamp)
    {
        await using var db = await dbFactory.CreateDbContextAsync();
        return await db.Users.AsNoTracking().FirstOrDefaultAsync(u => u.Id == id && u.SecurityStamp == stamp && !u.Disabled);
    }

    public async Task<IReadOnlyList<AppUser>> ListAsync()
    {
        await using var db = await dbFactory.CreateDbContextAsync();
        return await db.Users.AsNoTracking().OrderBy(u => u.Disabled).ThenBy(u => u.Login).ToListAsync();
    }

    public async Task<IReadOnlyList<SystemEvent>> ListEventsAsync(int limit = 200)
    {
        await using var db = await dbFactory.CreateDbContextAsync();
        return await db.SystemEvents.AsNoTracking().OrderByDescending(e => e.CreatedAt).ThenByDescending(e => e.Id).Take(limit).ToListAsync();
    }

    /// <summary>新增帳號並回傳暫時密碼（只有這一次看得到）。</summary>
    public async Task<string> CreateAsync(string login, string name, UserRoles roles, Actor admin)
    {
        var user = NewUser(login, name, roles);
        var password = TemporaryPassword(user);
        await using var db = await dbFactory.CreateDbContextAsync();
        if (await db.Users.AnyAsync(u => u.Login == user.Login)) throw new AccountException($"帳號 {user.Login} 已經存在。");
        db.Users.Add(user);
        db.SystemEvents.Add(admin.Event("新增帳號", user.Login, $"{user.DisplayName}：{roles.Label()}"));
        await db.SaveChangesAsync();
        return password;
    }

    public Task UpdateAsync(Guid id, string name, UserRoles roles, bool disabled, Actor admin) => ChangeAsync(id, async (db, user) =>
    {
        if (user.Roles.HasFlag(UserRoles.Admin) && !user.Disabled && (disabled || !roles.HasFlag(UserRoles.Admin))
            && !await db.Users.AnyAsync(u => u.Id != id && !u.Disabled && (u.Roles & UserRoles.Admin) != 0))
            throw new AccountException("這是最後一個可用的系統管理帳號，不能停用或取消系統管理角色。");

        var before = Describe(user);
        if (disabled != user.Disabled) user.SecurityStamp = Guid.NewGuid();
        (user.DisplayName, user.Roles, user.Disabled) = (CheckName(name), CheckRoles(roles), disabled);
        db.SystemEvents.Add(admin.Event("修改帳號", user.Login, $"{before} → {Describe(user)}"));
    });

    /// <summary>重設成新的暫時密碼並解除鎖定。</summary>
    public async Task<string> ResetPasswordAsync(Guid id, Actor admin)
    {
        var password = "";
        await ChangeAsync(id, (db, user) =>
        {
            password = TemporaryPassword(user);
            db.SystemEvents.Add(admin.Event("重設密碼", user.Login));
            return Task.CompletedTask;
        });
        return password;
    }

    public async Task<AppUser> ChangePasswordAsync(Guid id, string current, string password)
    {
        AppUser changed = null!;
        await ChangeAsync(id, (db, user) =>
        {
            if (current.Length > MaxPasswordLength || Hasher.VerifyHashedPassword(user, user.PasswordHash, current) == PasswordVerificationResult.Failed)
                throw new AccountException("目前的密碼不正確。");
            if (current == password) throw new AccountException("新密碼不能和目前的密碼相同。");
            SetPassword(user, password);
            db.SystemEvents.Add(ActorOf(user).Event("更換密碼", user.Login));
            changed = user;
            return Task.CompletedTask;
        });
        return changed;
    }

    public static Actor ActorOf(AppUser user) => new(user.DisplayName, user.Login);

    /// <summary>鎖住整張表再改：檢查「最後一個管理員」時，兩個管理員同時互相停用才不會都成功。</summary>
    private async Task ChangeAsync(Guid id, Func<AppDbContext, AppUser, Task> change)
    {
        await using var db = await dbFactory.CreateDbContextAsync();
        await using var transaction = await db.Database.BeginTransactionAsync();
        await db.Database.ExecuteSqlRawAsync("""LOCK TABLE "Users" IN EXCLUSIVE MODE""");
        var user = await db.Users.FirstOrDefaultAsync(u => u.Id == id) ?? throw new AccountException("找不到這個帳號。");
        await change(db, user);
        await db.SaveChangesAsync();
        await transaction.CommitAsync();
    }

    private static string Describe(AppUser u) => $"{u.DisplayName}：{u.Roles.Label()}{(u.Disabled ? "（停用）" : "")}";

    private static string Normalize(string login) => login.Trim().ToLowerInvariant();

    private static AppUser NewUser(string login, string name, UserRoles roles)
    {
        login = Normalize(login);
        if (login.Length is < 2 or > 50 || !login.All(c => char.IsAsciiLetterOrDigit(c) || c is '.' or '_' or '-' or '@'))
            throw new AccountException("帳號需為 2 到 50 個英文、數字或 . _ - @。");
        return new AppUser { Login = login, DisplayName = CheckName(name), Roles = CheckRoles(roles) };
    }

    private static string CheckName(string name) =>
        name.Trim() is { Length: > 0 and <= 50 } trimmed ? trimmed : throw new AccountException("請填寫姓名（最多 50 個字）。");

    private static UserRoles CheckRoles(UserRoles roles) =>
        roles != UserRoles.None && (roles & ~AllRoles) == 0 ? roles : throw new AccountException("請至少選擇一個角色。");

    private static void SetPassword(AppUser user, string password)
    {
        if (password.Length is < MinPasswordLength or > MaxPasswordLength)
            throw new AccountException($"密碼長度需為 {MinPasswordLength} 到 {MaxPasswordLength} 個字元。");
        user.PasswordHash = Hasher.HashPassword(user, password);
        (user.SecurityStamp, user.MustChangePassword, user.FailedLogins, user.LockedUntil) = (Guid.NewGuid(), false, 0, null);
    }

    private static string TemporaryPassword(AppUser user)
    {
        var password = RandomNumberGenerator.GetString("abcdefghjkmnpqrstuvwxyz23456789", 16);   // 去掉容易看錯的字
        SetPassword(user, password);
        user.MustChangePassword = true;
        return password;
    }
}
