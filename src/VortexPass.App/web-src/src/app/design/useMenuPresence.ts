import {useEffect,useState} from 'react';

export function useMenuPresence(open:boolean){
  const [present,setPresent]=useState(open);
  useEffect(()=>{
    if(open){setPresent(true);return;}
    if(!present)return;
    const reduced=matchMedia('(prefers-reduced-motion: reduce)').matches||document.documentElement.classList.contains('desktop-no-motion');
    const timer=window.setTimeout(()=>setPresent(false),reduced?0:150);
    return ()=>clearTimeout(timer);
  },[open,present]);
  return open||present;
}
