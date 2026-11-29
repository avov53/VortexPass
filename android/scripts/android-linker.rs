use std::process::Command;
fn main(){
 let from=std::env::var("VP_LONG_PREFIX").expect("VP_LONG_PREFIX");
 let to=std::env::var("VP_SHORT_PREFIX").expect("VP_SHORT_PREFIX");
 let clang=std::env::var("VP_NDK_CLANG").expect("VP_NDK_CLANG");
 let normalize=|s:String|s.replace(&from,&to).replace(&from.replace('\\',"/"),&to.replace('\\',"/")).replace(&from.replace('\\',"\\\\"),&to.replace('\\',"\\\\"));
 let mut cleanup=Vec::new();
 let args:Vec<_>=std::env::args_os().skip(1).map(|a|{
  let s=normalize(a.to_string_lossy().into_owned());
  if let Some(path)=s.strip_prefix('@') {
   let b=std::fs::read(path).expect("linker response file");
   let text=if b.starts_with(&[255,254]) {String::from_utf16(&b[2..].chunks_exact(2).map(|p|u16::from_le_bytes([p[0],p[1]])).collect::<Vec<_>>()).expect("utf16")}else{String::from_utf8(b).expect("utf8 linker response")};
   let dest=format!("{path}.ascii");std::fs::write(&dest,normalize(text)).expect("normalize linker response");cleanup.push(dest.clone());format!("@{dest}")
  }else{s}
 }).collect();
 let status=Command::new(clang).arg(format!("-L{}", std::env::var("VP_NDK_UNWIND").expect("VP_NDK_UNWIND"))).args(args).status().expect("NDK clang");
 for path in cleanup{let _=std::fs::remove_file(path);}
 std::process::exit(status.code().unwrap_or(1));
}

