namespace VortexPass.Core.Services;
public static class UpdateFileInstaller
{
    public static void Install(string staging,string target,Action<string> log,Action<string,string>? copy=null)
    {
        copy??=((from,to)=>File.Copy(from,to,true));
        var backup=Path.Combine(Path.GetTempPath(),"VortexPass-backup",Guid.NewGuid().ToString("N"));
        var installed=new List<(string Destination,bool Existed)>();
        var removed=new List<string>();
        var keepBackup=false;
        try
        {
            var stagingLua = Path.Combine(staging, "bin", "lua");
            var targetLua = Path.Combine(target, "bin", "lua");
            if (Directory.Exists(stagingLua) && Directory.Exists(targetLua))
            {
                foreach (var existingLua in Directory.GetFiles(targetLua, "*", SearchOption.AllDirectories))
                {
                    var relFromStaging = Path.GetRelativePath(target, existingLua);
                    if (File.Exists(Path.Combine(staging, relFromStaging))) continue;
                    var saved = Path.Combine(backup, relFromStaging);
                    Directory.CreateDirectory(Path.GetDirectoryName(saved)!);
                    copy(existingLua, saved);
                    removed.Add(existingLua);
                    File.Delete(existingLua);
                    log("Removed stale: " + relFromStaging);
                }
            }

            foreach(var source in Directory.GetFiles(staging,"*",SearchOption.AllDirectories))
            {
                var relative=Path.GetRelativePath(staging,source);var destination=Path.Combine(target,relative);var existed=File.Exists(destination);
                if(existed){var saved=Path.Combine(backup,relative);Directory.CreateDirectory(Path.GetDirectoryName(saved)!);copy(destination,saved);}
                Directory.CreateDirectory(Path.GetDirectoryName(destination)!);
                // Register before copying: an I/O failure can leave a partially overwritten file.
                installed.Add((destination,existed));copy(source,destination);log("Installed: "+relative);
            }
        }
        catch
        {
            foreach(var (destination,existed) in installed.AsEnumerable().Reverse())
            {
                try{if(existed)copy(Path.Combine(backup,Path.GetRelativePath(target,destination)),destination);else if(File.Exists(destination))File.Delete(destination);}
                catch(Exception ex){keepBackup=true;log("ROLLBACK ERROR: "+ex.Message+"; recoverable backup: "+backup);}
            }
            foreach (var oldPath in removed.AsEnumerable().Reverse())
            {
                try
                {
                    var saved = Path.Combine(backup, Path.GetRelativePath(target, oldPath));
                    if (File.Exists(saved))
                    {
                        Directory.CreateDirectory(Path.GetDirectoryName(oldPath)!);
                        copy(saved, oldPath);
                    }
                }
                catch (Exception ex) { keepBackup = true; log("ROLLBACK ERROR: " + ex.Message + "; recoverable backup: " + backup); }
            }
            throw;
        }
        finally
        {
            if(!keepBackup&&Directory.Exists(backup)){try{Directory.Delete(backup,true);}catch(Exception ex){log("Backup cleanup: "+ex.Message);}}
        }
    }
}
