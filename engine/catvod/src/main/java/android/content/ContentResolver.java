package android.content;

import android.net.Uri;
import java.io.InputStream;

public class ContentResolver {
    private final java.io.File profile;
    private final String packageName;
    public ContentResolver() {profile=null;packageName=null;}
    public ContentResolver(Context context) {profile=context.getFilesDir();packageName=context.getPackageName();}
    /** Only this host's persisted installation identifier is backed; Android system preferences stay absent. */
    public String getSecureSetting(String name) {
        if(!"android_id".equals(name)||profile==null)return null;
        try{return tv.engine.HostInstallationIdentity.get(profile,packageName);}
        catch(java.io.IOException error){throw new IllegalStateException("Cannot read the local host installation identity",error);}
    }
    public InputStream openInputStream(Uri uri) { return null; }
    public String getType(Uri uri) { return null; }
}
