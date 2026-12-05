import DesignSelect from "./DesignSelect";
import { useEffect, useState } from "react";
import { Button } from "@openai/apps-sdk-ui/components/Button";
import { postNativePayload, useNativeMessage } from "../NativeBridge";

const sites = {telegram:"Telegram Web",chatgpt:"ChatGPT",gemini:"Gemini"};
type Config = {protocol:string;host:string;port:number;username:string;sites:string[]};
export default function UserProxy(){
 const [config,setConfig]=useState<Config>({protocol:"https",host:"",port:443,username:"",sites:[]});
 const [password,setPassword]=useState("");
 const [status,setStatus]=useState({active:false,hasPassword:false,error:""});
 const [forgetPassword,setForgetPassword]=useState(false);
 const [busy,setBusy]=useState(false);
 const change=(fields:Partial<Config>)=>setConfig(old=>({...old,...fields}));
 useEffect(()=>postNativePayload({type:"userProxy.read"}),[]);
 useNativeMessage(message=>{
  if(message?.type!=="userProxy.status")return;
  setBusy(false);
  setStatus({active:message.active,hasPassword:message.hasPassword,error:message.error??""});
  if(!message.error){
   const {protocol,host,port,username,sites}=message;
   setConfig({ protocol: protocol ?? "https", host: host ?? "", port: port ?? 443, username: username ?? "", sites: Array.isArray(sites) ? sites : [] });
   setPassword("");setForgetPassword(false);
  }
 });
 return <section className="connection-panel">
  <h2>Пользовательский прокси</h2>
  <form onSubmit={event=>{event.preventDefault();setBusy(true);postNativePayload({type:"userProxy.start",config,password,forgetPassword});setPassword("");}}>
   <fieldset disabled={busy} className="warp-settings-grid">
    <label>Протокол<DesignSelect aria-label="Протокол" className="profile-input" value={config.protocol} onChange={e=>change({protocol:e.target.value})}><option value="https">HTTPS (CONNECT)</option><option value="socks5">SOCKS5</option></DesignSelect></label>
    <label>Сервер<input className="profile-input" required value={config.host} onChange={e=>change({host:e.target.value.trim()})}/></label>
    <label>Порт<input className="profile-input" type="number" required min={1} max={65535} value={config.port} onChange={e=>change({port:Number(e.target.value)})}/></label>
    <label>Логин<input className="profile-input" value={config.username} onChange={e=>change({username:e.target.value})}/></label>
    <label>Пароль<input className="profile-input" type="password" autoComplete="new-password" value={password} placeholder={status.hasPassword?"Сохранён в Windows":undefined} onChange={e=>setPassword(e.target.value)}/></label>
    {status.hasPassword&&<label><input type="checkbox" checked={forgetPassword} onChange={e=>setForgetPassword(e.target.checked)}/> Забыть сохранённый пароль</label>}
    <div className="proxy-sites" role="group" aria-label="Сайты через прокси">{Object.entries(sites).map(([id,name])=><label key={id}><input type="checkbox" checked={config.sites.includes(id)} onChange={e=>change({sites:e.target.checked?[...config.sites,id]:config.sites.filter(x=>x!==id)})}/> {name}</label>)}</div>
   </fieldset>
   <p role="status">{busy?"Проверяем прокси…":status.active?"Прокси включён":"Прокси отключён"}</p>
   {status.error&&<p role="alert">{status.error}</p>}
   <div className="warp-status-actions"><Button type="submit" color="primary" disabled={busy||config.sites.length===0}>Проверить и включить</Button>
   {status.active&&<Button type="button" color="secondary" disabled={busy} onClick={()=>{setBusy(true);postNativePayload({type:"userProxy.stop"});}}>Отключить прокси</Button>}</div>
  </form>
 </section>;
}
