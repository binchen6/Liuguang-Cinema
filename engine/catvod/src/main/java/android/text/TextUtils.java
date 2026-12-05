package android.text;

import java.util.Collection;
import java.util.regex.Pattern;

public final class TextUtils {
    public enum TruncateAt { START, MIDDLE, END, MARQUEE }
    private TextUtils() { }
    public static boolean isEmpty(CharSequence value) { return value == null || value.length() == 0; }
    public static boolean isDigitsOnly(CharSequence value) { return value != null && value.chars().allMatch(Character::isDigit); }
    public static boolean equals(CharSequence a, CharSequence b) { return a == b || a != null && b != null && a.toString().contentEquals(b); }
    public static String join(CharSequence delimiter, Iterable<?> values) {
        var result = new StringBuilder(); boolean first = true;
        for (Object value : values) { if (!first) result.append(delimiter); result.append(value); first = false; }
        return result.toString();
    }
    public static String join(CharSequence delimiter, Collection<?> values) { return join(delimiter, (Iterable<?>)values); }
    public static String join(CharSequence delimiter, Object[] values) { return join(delimiter, java.util.Arrays.asList(values)); }
    public static String[] split(String text, String expression) { return text.isEmpty() ? new String[0] : text.split(expression, -1); }
    public static String[] split(String text, Pattern expression) { return text.isEmpty() ? new String[0] : expression.split(text, -1); }
    public static CharSequence concat(CharSequence... values) { return String.join("", java.util.Arrays.stream(values).map(String::valueOf).toArray(String[]::new)); }
    public static int indexOf(CharSequence text, char ch) { return text == null ? -1 : text.toString().indexOf(ch); }
    public static int lastIndexOf(CharSequence text, char ch) { return text == null ? -1 : text.toString().lastIndexOf(ch); }
    public static String substring(CharSequence text, int start, int end) { return text.subSequence(start, end).toString(); }
    public static int getLayoutDirectionFromLocale(java.util.Locale locale) {
        if (locale == null || locale.equals(java.util.Locale.ROOT)) return 0;
        if (!locale.getScript().isEmpty()) return locale.getScript().equals("Arab") || locale.getScript().equals("Hebr") ? 1 : 0;
        String name = locale.getDisplayName(locale);
        if (name.isEmpty()) return 0;
        byte direction = Character.getDirectionality(name.codePointAt(0));
        return direction == Character.DIRECTIONALITY_RIGHT_TO_LEFT || direction == Character.DIRECTIONALITY_RIGHT_TO_LEFT_ARABIC ? 1 : 0;
    }
    public static boolean startsWith(CharSequence text, CharSequence prefix) { return text != null && text.toString().startsWith(prefix.toString()); }
    public static boolean endsWith(CharSequence text, CharSequence suffix) { return text != null && text.toString().endsWith(suffix.toString()); }
    public static boolean contains(CharSequence text, CharSequence sequence) { return text != null && text.toString().contains(sequence); }
}
