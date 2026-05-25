using Microsoft.Data.Sqlite;
using Telegram.Bot;
using Telegram.Bot.Types;
using Telegram.Bot.Types.Enums;
using Telegram.Bot.Types.ReplyMarkups;

Console.OutputEncoding = System.Text.Encoding.UTF8;

// ════════════════════════════════════════════════════════════════════
//   ⚙️  SOZLAMALAR
// ════════════════════════════════════════════════════════════════════
const string BOT_TOKEN = "8999912886:AAGIvAwJXof9lbwZWAc9fPdVLEqb5cnu8Qk";
const long ADMIN_GROUP_ID = 0L;
const int MAX_WARNINGS = 3;
const int FLOOD_SECONDS = 1;
const int FLOOD_MAX_MSG = 3;
const string DB_PATH = "moderator.db";

// ════════════════════════════════════════════════════════════════════
//   🗄  DATABASE
// ════════════════════════════════════════════════════════════════════
void InitDb()
{
    using var con = new SqliteConnection($"Data Source={DB_PATH}");
    con.Open();
    var cmd = con.CreateCommand();
    cmd.CommandText = @"
        CREATE TABLE IF NOT EXISTS Warnings (
            UserId       INTEGER,
            ChatId       INTEGER,
            Username     TEXT,
            WarningCount INTEGER DEFAULT 0,
            PRIMARY KEY (UserId, ChatId));
        CREATE TABLE IF NOT EXISTS Stats (
            ChatId          INTEGER PRIMARY KEY,
            TotalMessages   INTEGER DEFAULT 0,
            DeletedMessages INTEGER DEFAULT 0,
            BannedUsers     INTEGER DEFAULT 0,
            TotalUsers      INTEGER DEFAULT 0);";
    cmd.ExecuteNonQuery();
}

async Task<int> AddWarning(long userId, long chatId, string username)
{
    using var con = new SqliteConnection($"Data Source={DB_PATH}");
    await con.OpenAsync();
    var cmd = con.CreateCommand();
    cmd.CommandText = @"
        INSERT INTO Warnings (UserId, ChatId, Username, WarningCount)
        VALUES ($u, $c, $n, 1)
        ON CONFLICT(UserId, ChatId) DO UPDATE SET
            WarningCount = WarningCount + 1,
            Username     = $n;
        SELECT WarningCount FROM Warnings WHERE UserId=$u AND ChatId=$c;";
    cmd.Parameters.AddWithValue("$u", userId);
    cmd.Parameters.AddWithValue("$c", chatId);
    cmd.Parameters.AddWithValue("$n", username);
    return Convert.ToInt32(await cmd.ExecuteScalarAsync());
}

async Task ResetWarnings(long userId, long chatId)
{
    using var con = new SqliteConnection($"Data Source={DB_PATH}");
    await con.OpenAsync();
    var cmd = con.CreateCommand();
    cmd.CommandText = "DELETE FROM Warnings WHERE UserId=$u AND ChatId=$c;";
    cmd.Parameters.AddWithValue("$u", userId);
    cmd.Parameters.AddWithValue("$c", chatId);
    await cmd.ExecuteNonQueryAsync();
}

async Task IncrStat(long chatId, string field)
{
    using var con = new SqliteConnection($"Data Source={DB_PATH}");
    await con.OpenAsync();
    var cmd = con.CreateCommand();
    cmd.CommandText = $@"
        INSERT INTO Stats (ChatId, {field}) VALUES ($c, 1)
        ON CONFLICT(ChatId) DO UPDATE SET {field} = {field} + 1;";
    cmd.Parameters.AddWithValue("$c", chatId);
    await cmd.ExecuteNonQueryAsync();
}

async Task<(int msgs, int deleted, int banned, int users)> GetStats(long chatId)
{
    using var con = new SqliteConnection($"Data Source={DB_PATH}");
    await con.OpenAsync();
    var cmd = con.CreateCommand();
    cmd.CommandText = "SELECT TotalMessages, DeletedMessages, BannedUsers, TotalUsers FROM Stats WHERE ChatId=$c;";
    cmd.Parameters.AddWithValue("$c", chatId);
    using var r = await cmd.ExecuteReaderAsync();
    if (await r.ReadAsync())
        return (r.GetInt32(0), r.GetInt32(1), r.GetInt32(2), r.GetInt32(3));
    return (0, 0, 0, 0);
}

// ════════════════════════════════════════════════════════════════════
//   🌊  ANTI-FLOOD
// ════════════════════════════════════════════════════════════════════
var floodTracker = new Dictionary<(long, long), List<DateTime>>();
var mutedUntil = new Dictionary<(long, long), DateTime>();

bool IsFlood(long userId, long chatId)
{
    var key = (userId, chatId);
    var now = DateTime.UtcNow;

    if (mutedUntil.TryGetValue(key, out var until) && now < until)
        return true;

    if (!floodTracker.ContainsKey(key))
        floodTracker[key] = new List<DateTime>();

    floodTracker[key].RemoveAll(t => (now - t).TotalSeconds > FLOOD_SECONDS);
    floodTracker[key].Add(now);

    if (floodTracker[key].Count >= FLOOD_MAX_MSG)
    {
        mutedUntil[key] = now.AddMinutes(5);
        floodTracker[key].Clear();
        return true;
    }
    return false;
}

// ════════════════════════════════════════════════════════════════════
//   🔍  SPAM DETECTION
// ════════════════════════════════════════════════════════════════════
string[] spamPatterns = { "http://", "https://", "t.me/", "www.", "casino", "bit.ly", "tinyurl" };

bool IsSpam(string? text)
{
    if (string.IsNullOrWhiteSpace(text)) return false;
    var low = text.ToLower();
    foreach (var p in spamPatterns)
        if (low.Contains(p)) return true;
    return false;
}

string SpamReason(string? text)
{
    if (text == null) return "Noma'lum";
    var low = text.ToLower();
    if (low.Contains("http") || low.Contains("www.") || low.Contains("t.me"))
        return "🔗 Link topildi";
    if (low.Contains("casino"))
        return "🎰 Casino reklama";
    return "🚫 Spam kontent";
}

// ════════════════════════════════════════════════════════════════════
//   ⌨️  KLAVIATURALAR
// ════════════════════════════════════════════════════════════════════
InlineKeyboardMarkup AdminPanel() => new InlineKeyboardMarkup(new[]
{
    new[] { InlineKeyboardButton.WithCallbackData("🚫 Ban User",       "admin_ban"),
            InlineKeyboardButton.WithCallbackData("🗑 Delete Message", "admin_delete") },
    new[] { InlineKeyboardButton.WithCallbackData("📊 Stats",          "admin_stats"),
            InlineKeyboardButton.WithCallbackData("⚠️ Warn User",      "admin_warn") },
    new[] { InlineKeyboardButton.WithCallbackData("🔇 Mute User",      "admin_mute"),
            InlineKeyboardButton.WithCallbackData("✅ Unmute",          "admin_unmute") },
    new[] { InlineKeyboardButton.WithCallbackData("📋 Rules",          "admin_rules") }
});

InlineKeyboardMarkup MainMenu() => new InlineKeyboardMarkup(new[]
{
    new[] { InlineKeyboardButton.WithCallbackData("📜 Qoidalar",   "show_rules"),
            InlineKeyboardButton.WithCallbackData("🛠 Admin Panel", "show_panel") },
    new[] { InlineKeyboardButton.WithCallbackData("ℹ️ Yordam",     "show_help") }
});

// ════════════════════════════════════════════════════════════════════
//   🛠  YORDAMCHI FUNKSIYALAR
// ════════════════════════════════════════════════════════════════════
async Task<bool> IsAdmin(TelegramBotClient bot, long chatId, long userId)
{
    try
    {
        var m = await bot.GetChatMemberAsync(chatId, userId);
        return m.Status == ChatMemberStatus.Administrator ||
               m.Status == ChatMemberStatus.Creator;
    }
    catch { return false; }
}

async Task BanUser(TelegramBotClient bot, long chatId, long userId, string username)
{
    try
    {
        await bot.BanChatMemberAsync(chatId, userId);
        await ResetWarnings(userId, chatId);
        await IncrStat(chatId, "BannedUsers");
        await bot.SendTextMessageAsync(chatId,
            $"🚫 *@{username} ban qilindi!*",
            parseMode: ParseMode.Markdown);
        Console.WriteLine($"[BAN] User: {username} (ID: {userId})");
    }
    catch (Exception ex)
    {
        Console.WriteLine($"[BAN ERROR] {ex.Message}");
    }
}

async Task DelayDelete(TelegramBotClient bot, long chatId, int msgId, int ms)
{
    await Task.Delay(ms);
    try { await bot.DeleteMessageAsync(chatId, msgId); } catch { }
}

// ════════════════════════════════════════════════════════════════════
//   📨  MESSAGE HANDLER
// ════════════════════════════════════════════════════════════════════
async Task OnMessage(TelegramBotClient bot, Message msg)
{
    if (msg.From == null) return;

    var chatId = msg.Chat.Id;
    var user = msg.From;
    var uname = user.Username != null ? user.Username : user.FirstName;
    var chatType = msg.Chat.Type;

    // ── Private chat bloklash ──────────────────────────────────────
    if (chatType == ChatType.Private)
    {
        await bot.SendTextMessageAsync(chatId,
            "⚠️ Bu bot faqat SuperGroup uchun ishlaydi!\n" +
            "Guruhga qo'shing va admin qiling.");
        return;
    }

    // ── Console log ───────────────────────────────────────────────
    Console.WriteLine($"[GROUP] {msg.Chat.Title} | User: {uname} | Message: {msg.Text ?? "(media)"}");

    // ── Stats ─────────────────────────────────────────────────────
    await IncrStat(chatId, "TotalMessages");

    // ── Yangi a'zolar ─────────────────────────────────────────────
    if (msg.NewChatMembers != null && msg.NewChatMembers.Length > 0)
    {
        foreach (var m in msg.NewChatMembers)
        {
            if (m.IsBot) continue;
            var n = m.Username != null ? $"@{m.Username}" : m.FirstName;
            await bot.SendTextMessageAsync(chatId,
                $"👋 *Xush kelibsiz {n}!*\n" +
                $"⚠️ Iltimos qoidalarni o'qing: /rules",
                parseMode: ParseMode.Markdown);
            await IncrStat(chatId, "TotalUsers");
        }
        return;
    }

    // ── Commands ──────────────────────────────────────────────────
    if (msg.Text != null && msg.Text.StartsWith("/"))
    {
        await HandleCommand(bot, msg);
        return;
    }

    // ── Anti-Flood ────────────────────────────────────────────────
    if (IsFlood(user.Id, chatId))
    {
        try
        {
            await bot.DeleteMessageAsync(chatId, msg.MessageId);
            var muteTime = mutedUntil.ContainsKey((user.Id, chatId))
                ? mutedUntil[(user.Id, chatId)]
                : DateTime.UtcNow.AddMinutes(5);
            await bot.RestrictChatMemberAsync(chatId, user.Id,
                new ChatPermissions { CanSendMessages = false },
                untilDate: muteTime);
            var s = await bot.SendTextMessageAsync(chatId,
                $"🔇 *@{uname} mute qilindi!*\n📌 Sabab: Flood\n⏱ 5 daqiqa",
                parseMode: ParseMode.Markdown);
            _ = DelayDelete(bot, chatId, s.MessageId, 8000);
        }
        catch (Exception ex) { Console.WriteLine($"[FLOOD ERROR] {ex.Message}"); }
        return;
    }

    // ── Forward block ─────────────────────────────────────────────
    if (msg.ForwardFrom != null || msg.ForwardFromChat != null || msg.ForwardSenderName != null)
    {
        try
        {
            await bot.DeleteMessageAsync(chatId, msg.MessageId);
            await IncrStat(chatId, "DeletedMessages");
            var w = await AddWarning(user.Id, chatId, uname);
            var text = w >= MAX_WARNINGS
                ? $"🚫 @{uname} ban qilindi! (forward taqiqlangan)"
                : $"⚠️ @{uname}, forward taqiqlangan!\nOgohlantirish: *{w}/{MAX_WARNINGS}*";
            var s = await bot.SendTextMessageAsync(chatId, text, parseMode: ParseMode.Markdown);
            if (w >= MAX_WARNINGS)
                await BanUser(bot, chatId, user.Id, uname);
            _ = DelayDelete(bot, chatId, s.MessageId, 6000);
        }
        catch (Exception ex) { Console.WriteLine($"[FORWARD ERROR] {ex.Message}"); }
        return;
    }

    // ── Spam ──────────────────────────────────────────────────────
    if (IsSpam(msg.Text))
    {
        try
        {
            var reason = SpamReason(msg.Text);
            await bot.DeleteMessageAsync(chatId, msg.MessageId);
            await IncrStat(chatId, "DeletedMessages");
            var w = await AddWarning(user.Id, chatId, uname);
            Console.WriteLine($"[SPAM] User: {uname} | Reason: {reason}");
            var text = w >= MAX_WARNINGS
                ? $"🚫 @{uname} ban qilindi!\nSabab: {reason}"
                : $"❌ *Spam aniqlandi!*\n👤 @{uname}\n📌 {reason}\n⚠️ Ogohlantirish: *{w}/{MAX_WARNINGS}*";
            var s = await bot.SendTextMessageAsync(chatId, text, parseMode: ParseMode.Markdown);
            if (w >= MAX_WARNINGS)
                await BanUser(bot, chatId, user.Id, uname);
            _ = DelayDelete(bot, chatId, s.MessageId, 8000);
        }
        catch (Exception ex) { Console.WriteLine($"[SPAM ERROR] {ex.Message}"); }
        return;
    }

    // ── Admin guruhiga copy log ────────────────────────────────────
    if (ADMIN_GROUP_ID != 0 && msg.Text != null)
    {
        try
        {
            await bot.SendTextMessageAsync(ADMIN_GROUP_ID,
                $"📋 *Log:*\n" +
                $"👤 User: @{uname}\n" +
                $"💬 Xabar: {msg.Text}\n" +
                $"📍 Guruh: {msg.Chat.Title}",
                parseMode: ParseMode.Markdown);
        }
        catch { }
    }
}

// ════════════════════════════════════════════════════════════════════
//   🖥  COMMANDS
// ════════════════════════════════════════════════════════════════════
async Task HandleCommand(TelegramBotClient bot, Message msg)
{
    var chatId = msg.Chat.Id;
    var parts = msg.Text!.Split(' ');
    var command = parts[0].ToLower().TrimStart('/').Split('@')[0];

    switch (command)
    {
        case "start":
            await bot.SendTextMessageAsync(chatId,
                "🤖 *Welcome to Smart Moderator Bot*\n\n" +
                "📌 *Commands:*\n" +
                "• /rules — Guruh qoidalari\n" +
                "• /help — Yordam\n" +
                "• /panel — Admin panel\n" +
                "• /id — Guruh ID\n" +
                "• /stats — Statistika\n" +
                "• /warn — Ogohlantirish (reply)\n" +
                "• /ban — Ban (reply)\n" +
                "• /mute — Mute (reply)\n" +
                "• /unwarn — Warn bekor (reply)",
                parseMode: ParseMode.Markdown,
                replyMarkup: MainMenu());
            break;

        case "rules":
            await bot.SendTextMessageAsync(chatId,
                "📜 *Guruh Qoidalari:*\n\n" +
                "❌ Spam taqiqlangan\n" +
                "❌ Reklama taqiqlangan\n" +
                "❌ Link tashlash mumkin emas\n" +
                "❌ Forward xabarlar taqiqlangan\n" +
                "❌ Flood taqiqlangan\n\n" +
                "⚠️ *3 ogohlantirish = Ban!*",
                parseMode: ParseMode.Markdown);
            break;

        case "help":
            await bot.SendTextMessageAsync(chatId,
                "ℹ️ *Yordam*\n\n" +
                "Bot avtomatik:\n" +
                "✅ Spam o'chiradi\n" +
                "✅ Forward bloklaydi\n" +
                "✅ Flood aniqlaydi\n" +
                "✅ 3 warn → ban qiladi",
                parseMode: ParseMode.Markdown);
            break;

        case "panel":
            if (!await IsAdmin(bot, chatId, msg.From!.Id))
            {
                await bot.SendTextMessageAsync(chatId, "⛔ Faqat adminlar!");
                return;
            }
            await bot.SendTextMessageAsync(chatId,
                "🛠 *Admin Panel*\n\nAmalni tanlang:",
                parseMode: ParseMode.Markdown,
                replyMarkup: AdminPanel());
            break;

        case "id":
            await bot.SendTextMessageAsync(chatId,
                $"📌 *Group ID:* `{chatId}`\n" +
                $"📝 *Nomi:* {msg.Chat.Title}",
                parseMode: ParseMode.Markdown);
            break;

        case "stats":
            var (msgs, deleted, banned, users) = await GetStats(chatId);
            await bot.SendTextMessageAsync(chatId,
                $"📊 *Statistika:*\n\n" +
                $"💬 Jami xabarlar: *{msgs}*\n" +
                $"🗑 O'chirilgan: *{deleted}*\n" +
                $"🚫 Ban qilingan: *{banned}*\n" +
                $"👥 Yangi a'zolar: *{users}*",
                parseMode: ParseMode.Markdown);
            break;

        case "warn":
            if (!await IsAdmin(bot, chatId, msg.From!.Id)) return;
            if (msg.ReplyToMessage?.From == null)
            {
                await bot.SendTextMessageAsync(chatId,
                    "ℹ️ Warn berish uchun xabarga reply qiling.");
                return;
            }
            var wTarget = msg.ReplyToMessage.From;
            var wName = wTarget.Username != null ? wTarget.Username : wTarget.FirstName;
            var wCount = await AddWarning(wTarget.Id, chatId, wName);
            if (wCount >= MAX_WARNINGS)
                await BanUser(bot, chatId, wTarget.Id, wName);
            else
                await bot.SendTextMessageAsync(chatId,
                    $"⚠️ *@{wName} ogohlantirildi!*\n📊 Ogohlantirish: *{wCount}/{MAX_WARNINGS}*",
                    parseMode: ParseMode.Markdown);
            break;

        case "ban":
            if (!await IsAdmin(bot, chatId, msg.From!.Id)) return;
            if (msg.ReplyToMessage?.From == null)
            {
                await bot.SendTextMessageAsync(chatId,
                    "ℹ️ Ban uchun xabarga reply qiling.");
                return;
            }
            var bTarget = msg.ReplyToMessage.From;
            var bName = bTarget.Username != null ? bTarget.Username : bTarget.FirstName;
            await BanUser(bot, chatId, bTarget.Id, bName);
            break;

        case "mute":
            if (!await IsAdmin(bot, chatId, msg.From!.Id)) return;
            if (msg.ReplyToMessage?.From == null)
            {
                await bot.SendTextMessageAsync(chatId,
                    "ℹ️ Mute uchun xabarga reply qiling.");
                return;
            }
            var mTarget = msg.ReplyToMessage.From;
            var mName = mTarget.Username != null ? mTarget.Username : mTarget.FirstName;
            await bot.RestrictChatMemberAsync(chatId, mTarget.Id,
                new ChatPermissions { CanSendMessages = false },
                untilDate: DateTime.UtcNow.AddMinutes(30));
            await bot.SendTextMessageAsync(chatId,
                $"🔇 *@{mName} mute qilindi!* 30 daqiqa.",
                parseMode: ParseMode.Markdown);
            break;

        case "unmute":
            if (!await IsAdmin(bot, chatId, msg.From!.Id)) return;
            if (msg.ReplyToMessage?.From == null) return;
            var umTarget = msg.ReplyToMessage.From;
            var umName = umTarget.Username != null ? umTarget.Username : umTarget.FirstName;
            await bot.RestrictChatMemberAsync(chatId, umTarget.Id,
                new ChatPermissions
                {
                    CanSendMessages = true,
                    CanSendOtherMessages = true,
                    CanAddWebPagePreviews = true
                });
            await bot.SendTextMessageAsync(chatId,
                $"✅ *@{umName} unmute qilindi!*",
                parseMode: ParseMode.Markdown);
            break;

        case "unwarn":
            if (!await IsAdmin(bot, chatId, msg.From!.Id)) return;
            if (msg.ReplyToMessage?.From == null) return;
            var uwTarget = msg.ReplyToMessage.From;
            var uwName = uwTarget.Username != null ? uwTarget.Username : uwTarget.FirstName;
            await ResetWarnings(uwTarget.Id, chatId);
            await bot.SendTextMessageAsync(chatId,
                $"✅ @{uwName} ning barcha ogohlantirishlari bekor qilindi.");
            break;
    }
}

// ════════════════════════════════════════════════════════════════════
//   🖱  CALLBACK (BUTTONS)
// ════════════════════════════════════════════════════════════════════
async Task OnCallback(TelegramBotClient bot, CallbackQuery cb)
{
    if (cb.Message == null) return;
    var chatId = cb.Message.Chat.Id;
    var messageId = cb.Message.MessageId;
    var data = cb.Data ?? "";

    await bot.AnswerCallbackQueryAsync(cb.Id);

    switch (data)
    {
        case "admin_ban":
            await bot.EditMessageTextAsync(chatId, messageId,
                "🚫 *Ban User*\n\nXabarga reply qilib /ban yozing.",
                parseMode: ParseMode.Markdown,
                replyMarkup: AdminPanel());
            break;

        case "admin_delete":
            await bot.EditMessageTextAsync(chatId, messageId,
                "🗑 *Delete Message*\n\nBot spam va forward xabarlarni avtomatik o'chiradi.",
                parseMode: ParseMode.Markdown,
                replyMarkup: AdminPanel());
            break;

        case "admin_stats":
            var (msgs, deleted, banned, users) = await GetStats(chatId);
            await bot.EditMessageTextAsync(chatId, messageId,
                $"📊 *Statistika:*\n\n" +
                $"💬 Jami xabarlar: *{msgs}*\n" +
                $"🗑 O'chirilgan: *{deleted}*\n" +
                $"🚫 Ban qilingan: *{banned}*\n" +
                $"👥 Yangi a'zolar: *{users}*",
                parseMode: ParseMode.Markdown,
                replyMarkup: AdminPanel());
            break;

        case "admin_warn":
            await bot.EditMessageTextAsync(chatId, messageId,
                "⚠️ *Warn User*\n\nXabarga reply qilib /warn yozing.\n_3 warn = Ban_",
                parseMode: ParseMode.Markdown,
                replyMarkup: AdminPanel());
            break;

        case "admin_mute":
            await bot.EditMessageTextAsync(chatId, messageId,
                "🔇 *Mute User*\n\nXabarga reply qilib /mute yozing.\n_30 daqiqa._",
                parseMode: ParseMode.Markdown,
                replyMarkup: AdminPanel());
            break;

        case "admin_unmute":
            await bot.EditMessageTextAsync(chatId, messageId,
                "✅ *Unmute User*\n\nXabarga reply qilib /unmute yozing.",
                parseMode: ParseMode.Markdown,
                replyMarkup: AdminPanel());
            break;

        case "admin_rules":
            await bot.EditMessageTextAsync(chatId, messageId,
                "📜 *Guruh Qoidalari:*\n\n" +
                "❌ Spam | ❌ Reklama | ❌ Link\n" +
                "❌ Forward | ❌ Flood\n\n" +
                "⚠️ *3 warn = Ban!*",
                parseMode: ParseMode.Markdown,
                replyMarkup: AdminPanel());
            break;

        case "show_rules":
            await bot.SendTextMessageAsync(chatId,
                "📜 *Guruh Qoidalari:*\n\n" +
                "❌ Spam taqiqlangan\n" +
                "❌ Reklama taqiqlangan\n" +
                "❌ Link tashlash mumkin emas\n" +
                "❌ Forward taqiqlangan\n\n" +
                "⚠️ *3 warn = Ban!*",
                parseMode: ParseMode.Markdown);
            break;

        case "show_panel":
            await bot.SendTextMessageAsync(chatId,
                "🛠 *Admin Panel*",
                parseMode: ParseMode.Markdown,
                replyMarkup: AdminPanel());
            break;

        case "show_help":
            await bot.SendTextMessageAsync(chatId,
                "ℹ️ *Yordam*\n\n" +
                "/start /rules /help /panel\n" +
                "/id /stats /warn /ban /mute /unmute /unwarn",
                parseMode: ParseMode.Markdown);
            break;
    }
}

// ════════════════════════════════════════════════════════════════════
//   🚀  ISHGA TUSHIRISH
// ════════════════════════════════════════════════════════════════════
InitDb();

var bot = new TelegramBotClient(BOT_TOKEN);
var me = await bot.GetMeAsync();

Console.WriteLine("╔══════════════════════════════════════╗");
Console.WriteLine($"║  🤖 Bot: @{me.Username,-28}║");
Console.WriteLine("║  🛡  Spam | Forward | Flood ON       ║");
Console.WriteLine("║  📦 SQLite DB aktiv                  ║");
Console.WriteLine("╚══════════════════════════════════════╝");
Console.WriteLine("✅ Ishlamoqda... To'xtatish uchun ENTER bosing.\n");

var offset = 0;

while (true)
{
    try
    {
        var updates = await bot.GetUpdatesAsync(
            offset: offset,
            timeout: 30,
            allowedUpdates: new[] { UpdateType.Message, UpdateType.CallbackQuery });

        foreach (var update in updates)
        {
            offset = update.Id + 1;

            try
            {
                if (update.Type == UpdateType.Message && update.Message != null)
                    _ = OnMessage(bot, update.Message);

                else if (update.Type == UpdateType.CallbackQuery && update.CallbackQuery != null)
                    _ = OnCallback(bot, update.CallbackQuery);
            }
            catch (Exception ex)
            {
                Console.WriteLine($"[ERROR] {ex.Message}");
            }
        }
    }
    catch (Exception ex)
    {
        Console.WriteLine($"[POLLING ERROR] {ex.Message}");
        await Task.Delay(3000);
    }

    if (Console.KeyAvailable && Console.ReadKey(true).Key == ConsoleKey.Enter)
        break;
}

Console.WriteLine("🛑 Bot to'xtatildi.");