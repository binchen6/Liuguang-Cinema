package tv.engine;
import java.nio.file.*;import java.util.*;import java.util.zip.*;

/** Exercises real adapter loading and overload dispatch across a source class hierarchy. */
public final class SearchDispatchRegression {
 private static int checks;
 private static void check(boolean ok,String label){if(!ok)throw new AssertionError(label);checks++;System.out.println("PASS "+label);}
 private static Path fixture(Path root)throws Exception {
  Path sources=root.resolve("sources/com/github/catvod/spider"),classes=root.resolve("classes");Files.createDirectories(sources);Files.createDirectories(classes);
  var definitions=new LinkedHashMap<String,String>();
  definitions.put("BasePaged","extends com.github.catvod.crawler.Spider { public String searchContent(String key,boolean quick){return searchContent(key,quick,\"1\");} public String searchContent(String key,boolean quick,String page){return \"PARENT:\"+page+\":\"+key+\":\"+quick;} }");
  definitions.put("ChildTwo","extends BasePaged { public String searchContent(String key,boolean quick){return \"CHILD:\"+key+\":\"+quick;} }");
  definitions.put("ChildPaged","extends ChildTwo { public String searchContent(String key,boolean quick,String page){return \"PAGED:\"+page+\":\"+key+\":\"+quick;} }");
  definitions.put("SameClass","extends BasePaged { public String searchContent(String key,boolean quick){return \"TWO\";} public String searchContent(String key,boolean quick,String page){return \"SAME:\"+page;} }");
  definitions.put("Inherited","extends BasePaged { }");
  definitions.put("Spider","extends BasePaged { public String searchContent(String key,boolean quick,String page){return \"NAMED-SPIDER:\"+page;} }");
  definitions.put("TwoOnly","extends com.github.catvod.crawler.Spider { public String searchContent(String key,boolean quick){return \"TWO-ONLY\";} }");
  definitions.put("EmptyChild","extends BasePaged { public String searchContent(String key,boolean quick){return \"{\\\"list\\\":[]}\";} }");
  definitions.put("FailingChild","extends BasePaged { public String searchContent(String key,boolean quick){throw new IllegalStateException(\"owned source failure\");} }");
  var arguments=new ArrayList<String>(List.of("-encoding","UTF-8","-classpath",System.getProperty("java.class.path"),"-d",classes.toString()));
  for(var entry:definitions.entrySet()){Path source=sources.resolve(entry.getKey()+".java");Files.writeString(source,"package com.github.catvod.spider; public class "+entry.getKey()+" "+entry.getValue());arguments.add(source.toString());}
  var compiler=javax.tools.ToolProvider.getSystemJavaCompiler();
  if(compiler==null||compiler.run(null,null,null,arguments.toArray(String[]::new))!=0)throw new AssertionError("Source hierarchy fixture compilation failed");
  Path jar=root.resolve("sources.jar");
  try(var output=new ZipOutputStream(Files.newOutputStream(jar))) {for(String name:definitions.keySet()){String path="com/github/catvod/spider/"+name+".class";output.putNextEntry(new ZipEntry(path));output.write(Files.readAllBytes(classes.resolve(path)));output.closeEntry();}}
  return jar;
 }
 public static void main(String[] args)throws Exception {
  Path root=Path.of(args[0]).toAbsolutePath();Files.createDirectories(root);System.setProperty("tv.spider.dataDir",root.resolve("profile").toString());Path jar=fixture(root);
  var loader=new ExternalJarLoader(new DesktopApplication());String url=jar.toUri().toString();
  var child=loader.createSpider(url,"csp_ChildTwo");
  check(child.searchContent("三体",false,"1").equals("CHILD:三体:false"),"A concrete two-argument override wins over an inherited paged search");
  check(child.searchContent("三体",true,null).equals("CHILD:三体:true"),"Default first page and quick flag reach the concrete method");
  check(child.searchContent("三体",false,"2").equals("{\"list\":[]}"),"A non-paged override does not invent a second page through the parent implementation");
  var paged=loader.createSpider(url,"csp_ChildPaged");
  check(paged.searchContent("三体",false,"2").equals("PAGED:2:三体:false"),"A more specific paged override retains pagination");
  check(loader.createSpider(url,"csp_SameClass").searchContent("key",false,"3").equals("SAME:3"),"Both overloads on the same class prefer the paged contract");
  check(loader.createSpider(url,"csp_Inherited").searchContent("key",true,"2").equals("PARENT:2:key:true"),"A genuinely inherited paged implementation remains available");
  check(loader.createSpider(url,"csp_Spider").searchContent("key",false,"2").equals("NAMED-SPIDER:2"),"An adapter named Spider is not mistaken for the host SDK base");
  var two=loader.createSpider(url,"csp_TwoOnly");
  check(two.searchContent("key",false,"1").equals("TWO-ONLY"),"The host SDK empty pager cannot shadow a real two-argument implementation");
  check(two.searchContent("key",false,"2").equals("{\"list\":[]}"),"A two-only adapter reports no further page");
  check(loader.createSpider(url,"csp_EmptyChild").searchContent("key",false,"1").equals("{\"list\":[]}"),"A valid concrete empty result is preserved without parent fallback");
  boolean failed=false;try{loader.createSpider(url,"csp_FailingChild").searchContent("key",false,"1");}catch(IllegalStateException expected){failed=true;}
  check(failed,"Concrete adapter failures propagate instead of being masked by another overload");
  System.out.println(checks+" search dispatch checks passed");
 }
}
