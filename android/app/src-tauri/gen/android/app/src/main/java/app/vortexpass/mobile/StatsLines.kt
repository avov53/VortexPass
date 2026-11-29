package app.vortexpass.mobile
object StatsLines {
 fun format(values:Map<String,Any>):List<String>{val out=mutableListOf<String>();var line="";for((key,value)in values.toSortedMap()){if(!key.matches(Regex("[a-z_][a-z0-9_]{0,47}"))||value !is Number&&value !is Boolean)continue;val item="$key=$value";if(line.isNotEmpty()&&line.length+item.length+2>350){out.add(line);line=""};line+=if(line.isEmpty())item else "; $item"};if(line.isNotEmpty())out.add(line);return out}
}
