package android.content.pm;

public class PackageManager {
    public static final int PERMISSION_GRANTED = 0;
    public static final int PERMISSION_DENIED = -1;
    public static final String FEATURE_LEANBACK = "android.software.leanback";
    public static final String FEATURE_TELEVISION = "android.hardware.type.television";
    public static final int GET_SIGNATURES=64;
    public static class NameNotFoundException extends Exception {
        public NameNotFoundException() { }
        public NameNotFoundException(String name) {super(name);}
    }
    public ApplicationInfo getApplicationInfo(String name,int flags)throws NameNotFoundException {
        var app=android.app.ActivityThread.currentApplication();
        if(app==null||!app.getPackageName().equals(name))throw new NameNotFoundException(name);
        return app.getApplicationInfo();
    }
    public PackageInfo getPackageInfo(String name,int flags)throws NameNotFoundException {
        var info=new PackageInfo();info.applicationInfo=getApplicationInfo(name,flags);info.packageName=name;
        // This JVM application has no Android APK version or signing certificate.
        info.signatures=(flags&GET_SIGNATURES)==0?null:new Signature[0];return info;
    }
    public java.util.List<ApplicationInfo> getInstalledApplications(int flags) {
        var app=android.app.ActivityThread.currentApplication();
        return app==null?java.util.List.of():java.util.List.of(app.getApplicationInfo());
    }
    public android.content.Intent getLaunchIntentForPackage(String name) {return null;}
    public boolean hasSystemFeature(String name) { return false; }
    public CharSequence getApplicationLabel(ApplicationInfo info) { return info.loadLabel(this); }
}
