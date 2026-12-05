import {useId,useState,type ReactNode} from 'react';
import {Icon} from './Icon';

export default function Disclosure({title,className,children}:{title:ReactNode;className:string;children:ReactNode}){
  const [open,setOpen]=useState(false);
  const id=useId();
  return <section className={`${className} desktop-disclosure`}>
    <button type="button" aria-expanded={open} aria-controls={id} onClick={()=>setOpen(!open)}>
      {title}<Icon name="chevron" size={18}/>
    </button>
    <div id={id} className="disclosure-content" aria-hidden={!open}><div><div className="disclosure-fields" ref={element=>{if(element)element.inert=!open}}>{children}</div></div></div>
  </section>;
}
