package android.content.pm;

/** Metadata for the desktop compatibility application only. */
public class ApplicationInfo extends PackageItemInfo {
    public int targetSdkVersion;
    public String dataDir;
    public String sourceDir;
    public String publicSourceDir;
    public String nativeLibraryDir;
}
