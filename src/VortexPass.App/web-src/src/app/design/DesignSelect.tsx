import type { ReactNode } from "react";
import ChoiceSelect from "./ChoiceSelect";

export default function DesignSelect({children,value,onChange,disabled,id,className,"aria-label":label}: {
 children:ReactNode; value:string|number; disabled?:boolean; id?:string; className?:string;
 "aria-label"?:string; onChange:(event:{target:{value:string}})=>void;
}) {
 return <ChoiceSelect id={id} className={className} disabled={disabled} aria-label={label} value={String(value)} onValueChange={value=>onChange({target:{value}})}>{children}</ChoiceSelect>;
}
