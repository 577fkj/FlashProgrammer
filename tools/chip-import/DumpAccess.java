import com.healthmarketscience.jackcess.*;
import java.io.*;
import java.nio.charset.StandardCharsets;
import java.util.*;
public class DumpAccess {
  static String q(Object v) {
    if (v==null) return "null";
    if (v instanceof Number || v instanceof Boolean) return v.toString();
    if (v instanceof byte[]) v=Base64.getEncoder().encodeToString((byte[])v);
    StringBuilder s=new StringBuilder("\"");
    for(char c:v.toString().toCharArray()) {
      if(c=='\\'||c=='\"') s.append('\\').append(c);
      else if(c<32) s.append(String.format("\\u%04x",(int)c));
      else s.append(c);
    }
    return s.append('"').toString();
  }
  public static void main(String[] a) throws Exception {
    try(Database d=new DatabaseBuilder(new File(a[0])).setReadOnly(true).setCodecProvider(new com.healthmarketscience.jackcess.crypt.CryptCodecProvider()).open();
        PrintWriter w=new PrintWriter(a[1], "UTF-8")) {
      w.print("{");boolean first=true;
      for(String name:d.getTableNames()) {
        if (!Arrays.asList("ChipName", "Manuf", "ChipType", "MemoryType").contains(name)) continue;
        Table t=d.getTable(name);
        System.out.println(name+" rows="+t.getRowCount());
        if(!first) w.print(",");first=false;
        w.print(q(name)+":[");boolean rowFirst=true;int rowCount=0;
        for(Row r:t) {
          rowCount++;
          if(!rowFirst) w.print(",");rowFirst=false;
          w.print("{");boolean colFirst=true;
          for(Map.Entry<String,Object> e:r.entrySet()) {
            if(!colFirst) w.print(",");colFirst=false;
            w.print(q(e.getKey())+":"+q(e.getValue()));
          }
          w.print("}");
        }
        if(rowCount!=t.getRowCount()) throw new IOException("Table row count mismatch: "+name);
        w.print("]");
      }
      w.print("}");
    }
  }
}

