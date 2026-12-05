package android.text;

import org.jsoup.Jsoup;
import org.jsoup.nodes.Element;
import org.jsoup.nodes.Node;
import org.jsoup.nodes.TextNode;
import org.jsoup.select.NodeVisitor;

/** Headless HTML-to-text compatibility used by source metadata parsers. */
public final class Html {
    public static final int FROM_HTML_MODE_LEGACY = 0;
    public static final int FROM_HTML_MODE_COMPACT = 63;
    private Html() { }
    public static Spanned fromHtml(String source) { return fromHtml(source, FROM_HTML_MODE_LEGACY); }
    public static Spanned fromHtml(String source, int flags) {
        var text = new StringBuilder();
        Jsoup.parse(source == null ? "" : source).body().traverse(new NodeVisitor() {
            public void head(Node node, int depth) {
                if (node instanceof TextNode value) text.append(value.getWholeText().replaceAll("[\\t\\r\\n ]+", " "));
                else if (node instanceof Element element && element.normalName().equals("br")) text.append('\n');
            }
            public void tail(Node node, int depth) {
                if (node instanceof Element element && (element.normalName().equals("p") || element.normalName().equals("div") || element.normalName().equals("li")))
                    text.append(flags == FROM_HTML_MODE_COMPACT ? "\n" : "\n\n");
            }
        });
        return new PlainText(text.toString());
    }

    private record PlainText(String value) implements Spanned {
        public int length() { return value.length(); }
        public char charAt(int index) { return value.charAt(index); }
        public CharSequence subSequence(int start, int end) { return new PlainText(value.substring(start, end)); }
        public String toString() { return value; }
        @SuppressWarnings("unchecked") public <T> T[] getSpans(int start, int end, Class<T> type) { return (T[]) java.lang.reflect.Array.newInstance(type, 0); }
        public int getSpanStart(Object tag) { return -1; }
        public int getSpanEnd(Object tag) { return -1; }
        public int getSpanFlags(Object tag) { return 0; }
        public int nextSpanTransition(int start, int limit, Class<?> type) { return limit; }
    }
}
