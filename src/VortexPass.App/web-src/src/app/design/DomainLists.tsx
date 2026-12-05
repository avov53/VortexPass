import SlidingSegments from "./SlidingSegments";
import {useId,useState} from "react";
import {postNativePayload,useNativeMessage} from "../NativeBridge";
import type {NativeState} from "../NativeState";

const labels=["Zapret2","WARP (Cloudflare)","Исключения"];
const routeId="shared-warp-domains";
export default function DomainLists({app}:{app:NativeState}){
 const id=useId();
 const [active,setActive]=useState(0);
 const [draft,setDraft]=useState(()=>[app.domains.bypass.join("\n"),(app.warp.profiles?.find(route=>route.id===routeId)?.domains??[]).join("\n"),app.domains.exclusions.join("\n")]);
 const [message,setMessage]=useState("");
 const [pending,setPending]=useState(false);
 const [error,setError]=useState(false);
 useNativeMessage(m=>{
  if(m?.type!=="domains.shared.result")return;
  setPending(false);
  setError(!m.success);
  setMessage(m.detail);
 });
 function save(){
  const lists=draft.map(text=>text.split(/\r?\n/).map(x=>x.trim()).filter(Boolean));
  const invalid=lists.findIndex(values=>values.some(value=>! /^(?:\*\.)?(?:[\p{L}\p{N}](?:[\p{L}\p{N}-]{0,61}[\p{L}\p{N}])?\.)+[\p{L}\p{N}](?:[\p{L}\p{N}-]{0,61}[\p{L}\p{N}])?\.?$/u.test(value)));
  if(invalid>=0){setActive(invalid);setError(true);setMessage("Введите по одному домену на строку.");return;}
  setPending(true);
  setMessage("");
  postNativePayload({type:"domains.shared.save",bypass:lists[0],warp:lists[1],exclusions:lists[2]});
 }
 return <section className="shared-domains"><h3>Общие списки доменов</h3>
  <SlidingSegments label="Списки доменов" options={labels} active={active} onChange={setActive}/>
  <label htmlFor={id}>{labels[active]} · один домен на строку</label>
  <textarea id={id} className="profile-input domains-input" value={draft[active]} disabled={pending} placeholder="example.com" onChange={event=>{
   const value=event.currentTarget.value;setDraft(old=>old.map((entry,i)=>i===active?value:entry));setMessage("");
  }}/>
  <div className="domain-actions"><span role={error?"alert":"status"}>{message}</span><button type="button" className="glass-primary" disabled={pending||app.controlsBusy} onClick={save}>Сохранить списки</button></div>
 </section>;
}
