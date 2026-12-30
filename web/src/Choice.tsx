import {Dropdown, Option} from '@fluentui/react-components';

type ChoiceProps<T extends string> = {
  label: string;
  value: T;
  options: readonly (readonly [T, string])[];
  onChange: (value: T) => void;
};

export function Choice<T extends string>({label, value, options, onChange}: ChoiceProps<T>) {
  const selected = options.find(([key]) => key === value);
  return <Dropdown className="choice" aria-label={label} value={selected?.[1] ?? ''}
    selectedOptions={selected ? [value] : []} listbox={{className: 'choice-list'}}
    onOptionSelect={(_, {optionValue}) => {
      const option = options.find(([key]) => key === optionValue);
      if (option) onChange(option[0]);
    }}>
    {options.map(([key, text]) => <Option key={key} value={key}>{text}</Option>)}
  </Dropdown>;
}

export function ChoiceField<T extends string>(props: ChoiceProps<T>) {
  return <div className="field"><span>{props.label}</span><Choice {...props}/></div>;
}
