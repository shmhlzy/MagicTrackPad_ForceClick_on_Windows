using System;
using System.Linq;
using System.Xml;
using Xml = TrackpadForceClick.OfficePreviewXml;

namespace TrackpadForceClick
{
    internal sealed class WordControlValue
    {
        internal string Text, Font;
        internal bool List, Uncertain;
        internal string Plain
        {
            get
            {
                string s = Font != null && Text.Length == 1 ? OfficeFonts.PlainSymbol(Font, Text[0]) : Text;
                return List ? s + " ▾" : s;
            }
        }
    }

    internal static class WordPreviewForms
    {
        private static string Val(XmlElement node) { return Xml.Attribute(node, "val"); }

        private static WordControlValue Check(XmlElement state, XmlElement props)
        {
            if (state == null) return Unknown(false);
            string value = Val(state);
            bool on = value == "1" || value == "true" || value == "on" || value.Length == 0;
            if (!on && !Xml.IsOff(value)) return Unknown(false);
            var custom = Xml.Child(props, on ? "checkedState" : "uncheckedState");
            char symbol;
            if (OfficeFonts.TrySymbol(Val(custom), out symbol))
            {
                string family = OfficeFonts.SafeName(Xml.Attribute(custom, "font"));
                if (family.Length > 0 || !OfficeFonts.IsPrivate(symbol))
                    return new WordControlValue { Text = symbol.ToString(), Font = family.Length == 0 ? "Segoe UI Symbol" : family };
            }
            return new WordControlValue { Text = on ? (props == null ? "☑" : "☒") : "☐", Font = "Segoe UI Symbol" };
        }

        private static WordControlValue Unknown(bool list)
        {
            return new WordControlValue { Text = list ? "〔选项待核对〕" : "〔状态待核对〕", Uncertain = true, List = list };
        }

        private static string Bounded(string text) { return text.Length <= 256 ? text : text.Substring(0,255) + "…"; }

        internal static WordControlValue Content(XmlElement sdt)
        {
            return ContentProperties(Xml.Child(sdt, "sdtPr"), Xml.Child(sdt, "sdtContent"), false);
        }

        internal static WordControlValue ContentProperties(XmlElement props, XmlElement saved, bool excerpt)
        {
            var box = Xml.Child(props, "checkbox");
            if (box != null)
            {
                var state = Xml.Child(box, "checked");
                if (state == null && excerpt) return null;
                if (state == null && saved != null && (!string.IsNullOrWhiteSpace(saved.InnerText) || saved.GetElementsByTagName("sym","*").Count > 0))
                    return null; // custom checkbox with only a cached glyph
                return Check(state, box);
            }
            var choices = Xml.Child(props, "dropDownList");
            bool combo = choices == null;
            if (combo) choices = Xml.Child(props, "comboBox");
            if (choices == null) return null;
            string displayed = saved == null ? "" : saved.InnerText.Trim();
            string last = Xml.Attribute(choices, "lastValue");
            if (last.Length != 0 && (!combo || displayed.Length == 0))
            {
                foreach (var item in Xml.Children(choices, "listItem").Take(2048))
                {
                    string label = Xml.Attribute(item,"displayText");
                    string id = Xml.Attribute(item,"value");
                    if (last == id || (id.Length == 0 && last == label))
                        return new WordControlValue { Text = Bounded(label.Length != 0 ? label : id), List = true };
                }
                return Unknown(true);
            }
            if (excerpt) return null;
            var placeholder = Xml.Child(props,"showingPlcHdr");
            if ((placeholder != null && !Xml.IsOff(Val(placeholder))) || displayed.Length == 0)
                return new WordControlValue { Text = "未选择", List = true };
            return new WordControlValue { Text = Bounded(displayed), List = true };
        }

        internal static WordControlValue Legacy(XmlElement field)
        {
            var data = Xml.Child(field, "ffData");
            var box = Xml.Child(data, "checkBox");
            if (box != null) return Check(Xml.Child(box,"checked") ?? Xml.Child(box,"default"), null);
            var choices = Xml.Child(data, "ddList");
            if (choices == null) return null;
            var index = Xml.Child(choices,"result") ?? Xml.Child(choices,"default");
            if (index == null) return null; // leave cached field text in place
            int selected = Xml.Integer(Val(index), -1);
            if (selected < 0 || selected >= 2048) return Unknown(true);
            var choice = Xml.Children(choices,"listEntry").Skip(selected).FirstOrDefault();
            return choice == null ? Unknown(true) : new WordControlValue { List = true, Text = Bounded(Val(choice)) };
        }
    }

    // A classic form field spans several runs. Consume its old result only if we rendered its metadata.
    internal sealed class WordFieldState
    {
        private int depth;
        internal bool Hidden { get { return depth != 0; } }

        internal WordControlValue Visit(XmlElement field)
        {
            string kind = Xml.Attribute(field, "fldCharType");
            if (Hidden)
            {
                if (kind == "end") depth--;
                else if (kind == "begin") depth++;
                return null;
            }
            if (kind != "begin") return null;
            var value = WordPreviewForms.Legacy(field);
            if (value != null) depth = 1;
            return value;
        }
    }
}
