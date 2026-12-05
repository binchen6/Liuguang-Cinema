package android.provider;

import android.content.ContentResolver;

/** Secure settings bridge. The identifier denotes this desktop installation; other Android values stay absent. */
public final class Settings {
    private Settings() { }
    public static final class Secure {
        public static final String ANDROID_ID = "android_id";
        private Secure() { }
        public static String getString(ContentResolver resolver, String name) {return resolver==null?null:resolver.getSecureSetting(name);}
    }
}
