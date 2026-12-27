using Microsoft.AspNetCore.Http.Features;
using System.IO.Compression;
using System.Diagnostics;
using System.Text.Json;
using System.Security.Cryptography;
using System.Text;
using SharpCompress.Archives;

var publicSite = string.Equals(Environment.GetEnvironmentVariable("MESH_PUBLIC_SITE"), "true", StringComparison.OrdinalIgnoreCase);
var builder = WebApplication.CreateBuilder(args);
var port = Environment.GetEnvironmentVariable("PORT") ?? "5080";
builder.WebHost.UseUrls($"http://0.0.0.0:{port}");
if (publicSite) builder.Environment.WebRootPath = Path.Combine(builder.Environment.ContentRootPath, "wwwroot-public");

// حدود نظرية كبيرة؛ الحد الفعلي يعتمد على القرص ونظام الملفات وطريقة المتصفح.
const long MaxUploadBytes = 10L * 1024 * 1024 * 1024 * 1024;
builder.WebHost.ConfigureKestrel(options =>
{
    options.Limits.MaxRequestBodySize = MaxUploadBytes;
});
builder.Services.Configure<FormOptions>(options =>
{
    options.MultipartBodyLengthLimit = MaxUploadBytes;
});

var app = builder.Build();
app.UseDefaultFiles();
app.UseStaticFiles();

var defaultGameRoot = @"C:\Program Files (x86)\Steam\steamapps\common\BeamNG.drive";

// mod_info بيانات وصفية وليست مجلد تثبيت داخل مجلد اللعبة.
var allowedRoots = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
{
    "vehicles", "art", "lua", "ui", "levels", "settings", "scripts"
};
var dataRoot = Environment.GetEnvironmentVariable("MESH_DATA_DIR");
var historyPath = Path.Combine(string.IsNullOrWhiteSpace(dataRoot) ? AppContext.BaseDirectory : dataRoot, "mesh-installed.json");

app.MapGet("/api/config", () => Results.Json(new { defaultGameRoot, allowedRoots = allowedRoots.OrderBy(x => x) }));
app.MapGet("/api/history", () =>
{
    try { return Results.Json(JsonSerializer.Deserialize<List<InstallRecord>>(File.ReadAllText(historyPath)) ?? new()); }
    catch { return Results.Json(new List<InstallRecord>()); }
});

// مكتبة السيارات التي يضيفها المستخدم بنفسه: البيانات والصور والأرشيفات تبقى خارج مجلد النشر.
var catalogRoot = !string.IsNullOrWhiteSpace(dataRoot) ? Path.Combine(dataRoot, "Catalog") : Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "MESH_GARAGE", "Catalog");
var catalogImages = Path.Combine(catalogRoot, "images");
var catalogArchives = Path.Combine(catalogRoot, "archives");
var catalogJson = Path.Combine(catalogRoot, "cars.json");
var adminFile = Path.Combine(catalogRoot, "admin.json");
string? adminSessionToken = null; // جلسة المدير صالحة طوال تشغيل البرنامج الحالي فقط.
const string AdminCookieName = "mesh_admin";

bool IsAdmin(HttpRequest request)
{
    var supplied = request.Cookies[AdminCookieName];
    return !string.IsNullOrEmpty(adminSessionToken) && !string.IsNullOrEmpty(supplied) &&
           CryptographicOperations.FixedTimeEquals(Encoding.UTF8.GetBytes(adminSessionToken), Encoding.UTF8.GetBytes(supplied));
}

(string Salt, string Hash)? ReadAdminCredentials()
{
    try
    {
        if (!File.Exists(adminFile)) return null;
        using var doc = JsonDocument.Parse(File.ReadAllText(adminFile));
        return (doc.RootElement.GetProperty("salt").GetString()!, doc.RootElement.GetProperty("hash").GetString()!);
    }
    catch { return null; }
}

string HashPassword(string password, string salt) => Convert.ToBase64String(
    Rfc2898DeriveBytes.Pbkdf2(password, Convert.FromBase64String(salt), 210000, HashAlgorithmName.SHA256, 32));

bool PasswordMatches(string password)
{
    var credentials = ReadAdminCredentials();
    if (credentials == null) return false;
    try
    {
        var expected = Convert.FromBase64String(credentials.Value.Hash);
        var actual = Convert.FromBase64String(HashPassword(password, credentials.Value.Salt));
        return CryptographicOperations.FixedTimeEquals(expected, actual);
    }
    catch { return false; }
}
Directory.CreateDirectory(catalogImages);
Directory.CreateDirectory(catalogArchives);

List<CarRecord> ReadCars()
{
    try { return JsonSerializer.Deserialize<List<CarRecord>>(File.Exists(catalogJson) ? File.ReadAllText(catalogJson) : "[]") ?? new(); }
    catch { return new(); }
}

void SaveCars(List<CarRecord> cars) => File.WriteAllText(catalogJson, JsonSerializer.Serialize(cars, new JsonSerializerOptions { WriteIndented = true }));

app.MapGet("/api/admin/status", (HttpRequest request) => Results.Json(new { configured = ReadAdminCredentials() != null, authenticated = IsAdmin(request) }));

app.MapPost("/api/admin/setup", async (HttpRequest request) =>
{
    if (ReadAdminCredentials() != null) return Results.Conflict(new { error = "تم إعداد كلمة مرور المدير مسبقًا." });
    var body = await request.ReadFromJsonAsync<AdminPasswordRequest>();
    if (body?.Password == null || body.Password.Length < 8)
        return Results.BadRequest(new { error = "كلمة المرور يجب أن تكون 8 أحرف على الأقل." });
    var salt = Convert.ToBase64String(RandomNumberGenerator.GetBytes(16));
    var hash = HashPassword(body.Password, salt);
    File.WriteAllText(adminFile, JsonSerializer.Serialize(new { salt, hash }));
    adminSessionToken = Convert.ToBase64String(RandomNumberGenerator.GetBytes(32));
    request.HttpContext.Response.Cookies.Append(AdminCookieName, adminSessionToken, new CookieOptions { HttpOnly = true, Secure = publicSite, SameSite = SameSiteMode.Strict, IsEssential = true, Path = "/" });
    return Results.Json(new { success = true });
});

app.MapPost("/api/admin/login", async (HttpRequest request) =>
{
    var body = await request.ReadFromJsonAsync<AdminPasswordRequest>();
    if (body?.Password == null || !PasswordMatches(body.Password))
        return Results.Json(new { error = "كلمة المرور غير صحيحة." }, statusCode: StatusCodes.Status401Unauthorized);
    adminSessionToken = Convert.ToBase64String(RandomNumberGenerator.GetBytes(32));
    request.HttpContext.Response.Cookies.Append(AdminCookieName, adminSessionToken, new CookieOptions { HttpOnly = true, Secure = publicSite, SameSite = SameSiteMode.Strict, IsEssential = true, Path = "/" });
    return Results.Json(new { success = true });
});

app.MapPost("/api/admin/logout", (HttpRequest request) =>
{
    adminSessionToken = null;
    request.HttpContext.Response.Cookies.Delete(AdminCookieName, new CookieOptions { SameSite = SameSiteMode.Strict, Path = "/" });
    return Results.Json(new { success = true });
});

app.MapGet("/api/cars", () => Results.Json(ReadCars().Select(c => new
{
    c.Id, c.Name, c.Description, c.Category, c.ArchiveName,
    imageUrl = $"/api/cars/{c.Id}/image",
    archiveUrl = $"/api/cars/{c.Id}/archive"
})));

app.MapDelete("/api/cars/{id}", (string id, HttpRequest request) =>
{
    if (!IsAdmin(request))
        return Results.Json(new { error = "حذف السيارات متاح للمدير فقط. سجّل دخول المدير أولاً." }, statusCode: StatusCodes.Status403Forbidden);
    if (!Guid.TryParseExact(id, "N", out _)) return Results.NotFound();

    var cars = ReadCars();
    var car = cars.FirstOrDefault(c => c.Id == id);
    if (car == null) return Results.NotFound(new { error = "السيارة غير موجودة في المكتبة." });

    cars.Remove(car);
    SaveCars(cars);

    void DeleteCatalogFile(string directory, string fileName)
    {
        if (string.IsNullOrWhiteSpace(fileName) || !string.Equals(Path.GetFileName(fileName), fileName, StringComparison.Ordinal)) return;
        var path = Path.Combine(directory, fileName);
        if (File.Exists(path)) File.Delete(path);
    }

    try
    {
        DeleteCatalogFile(catalogImages, car.ImageFile);
        DeleteCatalogFile(catalogArchives, car.ArchiveFile);
    }
    catch (IOException ex)
    {
        return Results.Json(new { success = true, warning = "حُذفت السيارة من المكتبة، لكن تعذر حذف أحد الملفات المرتبطة: " + ex.Message });
    }

    return Results.Json(new { success = true, message = "تم حذف السيارة وملفاتها من المكتبة." });
});

app.MapPost("/api/cars", async (HttpRequest request) =>
{
    if (!IsAdmin(request)) return Results.Json(new { error = "إضافة السيارات متاحة للمدير فقط. سجّل دخول المدير أولاً." }, statusCode: StatusCodes.Status403Forbidden);
    if (!request.HasFormContentType) return Results.BadRequest(new { error = "أرسل بيانات السيارة والصورة والأرشيف." });
    var form = await request.ReadFormAsync();
    var name = form["name"].ToString().Trim();
    var description = form["description"].ToString().Trim();
    var category = form["category"].ToString().Trim();
    var archive = form.Files.GetFile("archive");
    var image = form.Files.GetFile("image");
    if (string.IsNullOrWhiteSpace(name)) return Results.BadRequest(new { error = "اكتب اسم السيارة." });
    if (archive == null || archive.Length == 0) return Results.BadRequest(new { error = "اختر ملف السيارة ZIP أو RAR أو 7Z." });
    var ext = Path.GetExtension(archive.FileName).ToLowerInvariant();
    if (ext is not (".zip" or ".rar" or ".7z")) return Results.BadRequest(new { error = "صيغة الأرشيف غير مدعومة. استخدم ZIP أو RAR أو 7Z." });
    if (image == null || image.Length == 0) return Results.BadRequest(new { error = "اختر صورة للسيارة." });
    var imageExt = Path.GetExtension(image.FileName).ToLowerInvariant();
    var imageTypes = new Dictionary<string, string> { [".jpg"] = "image/jpeg", [".jpeg"] = "image/jpeg", [".png"] = "image/png", [".webp"] = "image/webp" };
    if (!imageTypes.ContainsKey(imageExt)) return Results.BadRequest(new { error = "الصورة يجب أن تكون JPG أو PNG أو WEBP." });

    var id = Guid.NewGuid().ToString("N");
    var archiveFile = id + ext;
    var imageFile = id + imageExt;
    await using (var output = new FileStream(Path.Combine(catalogArchives, archiveFile), FileMode.CreateNew, FileAccess.Write, FileShare.None))
        await archive.CopyToAsync(output);
    await using (var output = new FileStream(Path.Combine(catalogImages, imageFile), FileMode.CreateNew, FileAccess.Write, FileShare.None))
        await image.CopyToAsync(output);

    var cars = ReadCars();
    cars.Insert(0, new CarRecord(id, name, description, string.IsNullOrWhiteSpace(category) ? "سيارات" : category, archiveFile, imageFile, Path.GetFileName(archive.FileName)));
    SaveCars(cars);
    return Results.Json(new { success = true, id, name }, statusCode: StatusCodes.Status201Created);
});

app.MapGet("/api/cars/{id}/image", (string id) =>
{
    if (!Guid.TryParseExact(id, "N", out _) ) return Results.NotFound();
    var car = ReadCars().FirstOrDefault(c => c.Id == id);
    if (car == null) return Results.NotFound();
    var path = Path.Combine(catalogImages, car.ImageFile);
    if (!File.Exists(path)) return Results.NotFound();
    var contentType = Path.GetExtension(path).ToLowerInvariant() switch { ".png" => "image/png", ".webp" => "image/webp", _ => "image/jpeg" };
    return Results.File(path, contentType);
});

app.MapGet("/api/cars/{id}/archive", (string id) =>
{
    if (!Guid.TryParseExact(id, "N", out _)) return Results.NotFound();
    var car = ReadCars().FirstOrDefault(c => c.Id == id);
    if (car == null) return Results.NotFound();
    var path = Path.Combine(catalogArchives, car.ArchiveFile);
    return File.Exists(path) ? Results.File(path, "application/octet-stream", car.ArchiveName) : Results.NotFound();
});

if (!publicSite)
{
app.MapPost("/api/install", async (HttpRequest request) =>
{
    if (!request.HasFormContentType)
        return Results.BadRequest(new { error = "ارفع ملف ZIP أو RAR أو 7Z أو مجلد المود." });

    string temp = Path.Combine(Path.GetTempPath(), "MESH_GARAGE_" + Guid.NewGuid().ToString("N"));
    string stage = Path.Combine(temp, "stage");
    string backupRoot = "";
    var installed = new List<string>();
    var createdFiles = new List<string>();
    var backupsMade = new List<(string Original, string Backup)>();
    Directory.CreateDirectory(stage);

    try
    {
        var form = await request.ReadFormAsync();
        var files = form.Files.Where(f => f.Length > 0).ToList();
        if (files.Count == 0)
            return Results.BadRequest(new { error = "لم يتم اختيار ملفات." });

        var rootPath = form["gameRoot"].FirstOrDefault();
        if (string.IsNullOrWhiteSpace(rootPath)) rootPath = defaultGameRoot;
        try { rootPath = Path.GetFullPath(rootPath); }
        catch { return Results.BadRequest(new { error = "مسار اللعبة غير صالح." }); }

        if (!Directory.Exists(rootPath))
            return Results.BadRequest(new { error = "مسار اللعبة غير موجود. تحقق من المسار." });

        // نجمع الملفات في مجلد مؤقت أولاً، ولا نكتب أي شيء في اللعبة أثناء الفحص.
        var stagedRelativePaths = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var rejectedPaths = new List<string>();

        async Task StageFile(Stream input, string suppliedPath)
        {
            var relative = GetGameRelativePath(suppliedPath, allowedRoots);
            if (relative == null)
            {
                rejectedPaths.Add(suppliedPath);
                return;
            }

            var safeRelative = SafeRelative(relative);
            var stageDestination = SafeDestination(stage, safeRelative);
            Directory.CreateDirectory(Path.GetDirectoryName(stageDestination)!);
            await using var output = new FileStream(stageDestination, FileMode.Create, FileAccess.Write, FileShare.None);
            await input.CopyToAsync(output);
            stagedRelativePaths.Add(safeRelative);
        }

        for (int i = 0; i < files.Count; i++)
        {
            var file = files[i];
            var meshPath = form[$"meshPath_{i}"].FirstOrDefault();

            if (!string.IsNullOrWhiteSpace(meshPath))
            {
                await StageFile(file.OpenReadStream(), meshPath);
                continue;
            }

            var ext = Path.GetExtension(file.FileName).ToLowerInvariant();
            if (ext is not (".zip" or ".rar" or ".7z"))
                return Results.BadRequest(new { error = $"الملف {file.FileName}: الصيغ المدعومة ZIP وRAR و7Z. لا يتم تشغيل ملفات EXE." });

            var archivePath = Path.Combine(temp, Guid.NewGuid().ToString("N") + ext);
            await using (var fs = new FileStream(archivePath, FileMode.CreateNew, FileAccess.Write, FileShare.None))
                await file.CopyToAsync(fs);

            using var archive = ArchiveFactory.Open(archivePath);
            if (archive.Entries.Count() > 20000)
                return Results.BadRequest(new { error = "الأرشيف يحتوي عددًا كبيرًا جدًا من العناصر؛ رُفض قبل التثبيت." });

            foreach (var entry in archive.Entries)
            {
                if (entry.IsDirectory) continue;
                var key = entry.Key ?? "";
                var relative = GetGameRelativePath(key, allowedRoots);
                if (relative == null)
                {
                    rejectedPaths.Add(key);
                    continue;
                }

                var safeRelative = SafeRelative(relative);
                var stageDestination = SafeDestination(stage, safeRelative);
                Directory.CreateDirectory(Path.GetDirectoryName(stageDestination)!);
                using var input = entry.OpenEntryStream();
                await using var output = new FileStream(stageDestination, FileMode.Create, FileAccess.Write, FileShare.None);
                await input.CopyToAsync(output);
                stagedRelativePaths.Add(safeRelative);
            }
        }

        // الشرط الإلزامي لقبول مود السيارة: وجود ملف واحد على الأقل داخل vehicles/ وينتهي اسمه بـ .jbeam.
// بقية المجلدات (art, lua, ui, levels, settings, scripts) اختيارية تمامًا.
        var vehicleFiles = stagedRelativePaths
            .Where(p => p.StartsWith("vehicles/", StringComparison.OrdinalIgnoreCase))
            .ToList();

        var jbeamFiles = vehicleFiles
            .Where(p => p.EndsWith(".jbeam", StringComparison.OrdinalIgnoreCase))
            .ToList();

        var missing = new List<string>();
        if (vehicleFiles.Count == 0) missing.Add("vehicles/<اسم_السيارة>/");
        if (jbeamFiles.Count == 0) missing.Add("vehicles/<اسم_السيارة>/*.jbeam");

        if (missing.Count > 0)
        {
            return Results.BadRequest(new
            {
                error = "تم رفض المود: يجب أن يحتوي على مجلد vehicles/ وملف .jbeam واحد على الأقل داخله. لم يتم تغيير أي ملف في اللعبة.",
                missing,
                stagedFileCount = stagedRelativePaths.Count,
                ignoredFileCount = rejectedPaths.Count
            });
        }

        if (stagedRelativePaths.Count == 0)
            return Results.BadRequest(new { error = "لم يتم العثور على ملفات قابلة للتثبيت. لم يتم تغيير مجلد اللعبة." });

        // مرحلة التثبيت تبدأ فقط بعد نجاح الفحص الكامل.
        backupRoot = Path.Combine(rootPath, "MESH_GARAGE_Backups", DateTime.Now.ToString("yyyyMMdd_HHmmss_fff"));
        foreach (var relative in stagedRelativePaths)
        {
            var source = SafeDestination(stage, relative);
            var destination = SafeDestination(rootPath, relative);
            Directory.CreateDirectory(Path.GetDirectoryName(destination)!);

            if (File.Exists(destination))
            {
                var backup = SafeDestination(backupRoot, relative);
                Directory.CreateDirectory(Path.GetDirectoryName(backup)!);
                File.Copy(destination, backup, true);
                backupsMade.Add((destination, backup));
            }
            else
            {
                createdFiles.Add(destination);
            }

            File.Copy(source, destination, true);
            installed.Add(relative);
        }

        var record = new InstallRecord(
            DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss"),
            files.Select(f => f.FileName).Distinct().ToArray(),
            installed.Count,
            rootPath);

        List<InstallRecord> history;
        try { history = JsonSerializer.Deserialize<List<InstallRecord>>(File.Exists(historyPath) ? File.ReadAllText(historyPath) : "[]") ?? new(); }
        catch { history = new(); }

        history.Insert(0, record);
        File.WriteAllText(historyPath, JsonSerializer.Serialize(history.Take(100), new JsonSerializerOptions { WriteIndented = true }));

        return Results.Json(new
        {
            success = true,
            count = installed.Count,
            installed,
            backup = backupsMade.Count > 0 ? backupRoot : null,
            ignoredFileCount = rejectedPaths.Count
        });
    }
    catch (InvalidDataException ex)
    {
        RollBack(installed, createdFiles, backupsMade);
        return Results.BadRequest(new { error = "تم رفض المود ولم يكتمل التثبيت: " + ex.Message });
    }
    catch (Exception ex)
    {
        Console.Error.WriteLine("MESH GARAGE INSTALL ERROR:");
        Console.Error.WriteLine(ex.ToString());

        RollBack(installed, createdFiles, backupsMade);

        return Results.Problem(
            "فشل التثبيت وتمت محاولة التراجع عن التغييرات: " + ex.Message);
    }
    finally
    {
        try { Directory.Delete(temp, true); } catch { }
    }
});
}

if (!publicSite)
{
app.Lifetime.ApplicationStarted.Register(() =>
{
    try { Process.Start(new ProcessStartInfo("http://localhost:5080") { UseShellExecute = true }); } catch { }
});
}
app.Run();

static string? GetGameRelativePath(string suppliedPath, HashSet<string> allowedRoots)
{
    var normalized = (suppliedPath ?? "").Replace('\\', '/').TrimStart('/');
    var parts = normalized.Split('/', StringSplitOptions.RemoveEmptyEntries);
    if (parts.Any(p => p == "..") || normalized.Contains(':'))
        throw new InvalidDataException("مسار غير آمن داخل المود.");

    // يدعم الأرشيف الذي يضع الملفات داخل مجلد تغليف قبل vehicles.
    for (int i = 0; i < parts.Length; i++)
    {
        if (allowedRoots.Contains(parts[i]))
            return string.Join('/', parts.Skip(i));
    }
    return null;
}

static string SafeRelative(string path)
{
    var normalized = (path ?? "").Replace('\\', '/').TrimStart('/');
    if (normalized.Split('/').Any(p => p == "..") || normalized.Contains(':'))
        throw new InvalidDataException("مسار غير آمن داخل الملف.");
    return normalized;
}

static string SafeDestination(string root, string relative)
{
    var fullRoot = Path.GetFullPath(root).TrimEnd(Path.DirectorySeparatorChar) + Path.DirectorySeparatorChar;
    var dest = Path.GetFullPath(Path.Combine(fullRoot, relative.Replace('/', Path.DirectorySeparatorChar)));
    if (!dest.StartsWith(fullRoot, StringComparison.OrdinalIgnoreCase))
        throw new InvalidDataException("تم رفض مسار غير آمن.");
    return dest;
}

static void RollBack(List<string> installed, List<string> createdFiles, List<(string Original, string Backup)> backupsMade)
{
    foreach (var path in createdFiles.AsEnumerable().Reverse())
    {
        try { if (File.Exists(path)) File.Delete(path); } catch { }
    }
    foreach (var item in backupsMade.AsEnumerable().Reverse())
    {
        try
        {
            if (File.Exists(item.Backup))
            {
                Directory.CreateDirectory(Path.GetDirectoryName(item.Original)!);
                File.Copy(item.Backup, item.Original, true);
            }
        }
        catch { }
    }
}

record AdminPasswordRequest(string? Password);
record InstallRecord(string Date, string[] Files, int Count, string GameRoot);
record CarRecord(string Id, string Name, string Description, string Category, string ArchiveFile, string ImageFile, string ArchiveName);
