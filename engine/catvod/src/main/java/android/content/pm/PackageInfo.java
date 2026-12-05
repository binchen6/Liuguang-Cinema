package android.content.pm;

/** Metadata for the actual JVM application; Android-only version/signature fields remain absent. */
public class PackageInfo {
    public String packageName,versionName;
    public int versionCode;
    public long firstInstallTime,lastUpdateTime;
    public ApplicationInfo applicationInfo;
    public Signature[] signatures;
}
