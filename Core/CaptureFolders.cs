using System.IO;
using System.Security.AccessControl;
using System.Security.Principal;
namespace Podstrap.Core;

/// <summary>
/// 阻止 Roblox 往截图目录、录像目录里写新文件。
/// 做法：在目录本身加一条“拒绝新建文件/子目录”的权限，只针对当前用户，不继承到里面的文件。
/// 已有的截图和录像不动、不删，也仍然能打开。关掉开关就去掉这条权限，恢复原来的样子。
/// </summary>
public static class CaptureFolders
{
    public enum Kind { Screenshots, Videos }

    /// <summary>测试时放到测试目录里，绝不碰真实的图片和视频文件夹。</summary>
    static readonly string? TestBase = Paths.Testing ? Path.Combine(Paths.Root, "capture-test") : null;
    public static string Screenshots { get; } = Path.Combine(TestBase ?? Environment.GetFolderPath(Environment.SpecialFolder.MyPictures), TestBase == null ? "Roblox" : Path.Combine("Pictures", "Roblox"));
    public static string Videos { get; } = Path.Combine(TestBase ?? Environment.GetFolderPath(Environment.SpecialFolder.MyVideos), TestBase == null ? "Roblox" : Path.Combine("Videos", "Roblox"));
    public static string PathOf(Kind k) => k == Kind.Screenshots ? Screenshots : Videos;

    const FileSystemRights BlockRights = FileSystemRights.CreateFiles | FileSystemRights.CreateDirectories;
    static SecurityIdentifier Me => WindowsIdentity.GetCurrent().User!;

    static bool IsOurs(FileSystemAccessRule r) =>
        r.AccessControlType == AccessControlType.Deny && !r.IsInherited && r.IdentityReference == Me
        && (r.FileSystemRights & BlockRights) == BlockRights;

    /// <summary>目录现在是否被阻止写入。</summary>
    public static bool IsBlocked(Kind k)
    {
        var dir = PathOf(k);
        if (!Directory.Exists(dir)) return false;
        try
        {
            var acl = new DirectoryInfo(dir).GetAccessControl(AccessControlSections.Access);
            return acl.GetAccessRules(true, false, typeof(SecurityIdentifier)).Cast<FileSystemAccessRule>().Any(IsOurs);
        }
        catch { return false; }
    }

    /// <summary>
    /// 按开关设置目录。返回 null 表示成功，否则是失败原因。
    /// createdByUs：目录原来不存在、是我们为了阻止而建的；关闭时如果它还是空的就删掉，恢复成原来“没有这个目录”的状态。
    /// </summary>
    public static string? Apply(Kind k, bool block, ref bool createdByUs)
    {
        var dir = PathOf(k);
        try
        {
            if (block)
            {
                if (File.Exists(dir)) return $"{dir} 是一个文件，不是文件夹，没有改动";
                if (!Directory.Exists(dir))
                {
                    Directory.CreateDirectory(dir);
                    createdByUs = true;
                }
                if (IsBlocked(k)) return null;
                var info = new DirectoryInfo(dir);
                var acl = info.GetAccessControl(AccessControlSections.Access);
                acl.AddAccessRule(new FileSystemAccessRule(Me, BlockRights, InheritanceFlags.None, PropagationFlags.None, AccessControlType.Deny));
                info.SetAccessControl(acl);
                return IsBlocked(k) ? null : "权限没有生效";
            }
            if (Directory.Exists(dir))
            {
                var info = new DirectoryInfo(dir);
                var acl = info.GetAccessControl(AccessControlSections.Access);
                var ours = acl.GetAccessRules(true, false, typeof(SecurityIdentifier)).Cast<FileSystemAccessRule>().Where(IsOurs).ToList();
                if (ours.Count > 0)
                {
                    foreach (var r in ours) acl.RemoveAccessRuleSpecific(r);
                    info.SetAccessControl(acl);
                }
                if (createdByUs && !Directory.EnumerateFileSystemEntries(dir).Any())
                {
                    try { Directory.Delete(dir); } catch { }
                }
            }
            createdByUs = false;
            return IsBlocked(k) ? "没能恢复写入权限" : null;
        }
        catch (Exception e) { return e.Message; }
    }

    /// <summary>启动时和定时检查：开关开着但目录被 Roblox 删掉重建了，就重新加上阻止。</summary>
    public static void Ensure(Settings s)
    {
        if (s.BlockScreenshots && !IsBlocked(Kind.Screenshots)) { var c = s.BlockScreenshotsCreated; Apply(Kind.Screenshots, true, ref c); s.BlockScreenshotsCreated = c; }
        if (s.BlockVideos && !IsBlocked(Kind.Videos)) { var c = s.BlockVideosCreated; Apply(Kind.Videos, true, ref c); s.BlockVideosCreated = c; }
        // 开关关着但阻止还在（比如上次改到一半退出了），就恢复写入。
        if (!s.BlockScreenshots && IsBlocked(Kind.Screenshots)) { var c = s.BlockScreenshotsCreated; Apply(Kind.Screenshots, false, ref c); s.BlockScreenshotsCreated = c; }
        if (!s.BlockVideos && IsBlocked(Kind.Videos)) { var c = s.BlockVideosCreated; Apply(Kind.Videos, false, ref c); s.BlockVideosCreated = c; }
    }
}

