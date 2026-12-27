namespace PCasa.App.Services;

// Explicit uppercase operators preserve ordinary natural-language searches.
// Bare multiword terms retain the original substring semantics.
public sealed class BooleanTextSearch
{
    private enum Kind { Text, And, Or, Not, Open, Close }
    private sealed record Token(Kind Kind,string Text="",bool Quoted=false);
    private readonly Func<Func<string,bool,bool>,bool> _evaluate;
    private BooleanTextSearch(Func<Func<string,bool,bool>,bool> evaluate)=>_evaluate=evaluate;
    public bool Matches(Func<string,bool,bool> term)=>_evaluate(term);

    // false: incomplete/invalid expression; true/null: use legacy search.
    public static bool TryCompile(string text,out BooleanTextSearch? expression)
    {
        expression=null;
        if(text.Length==0)return true;
        var tokens=new List<Token>();
        var term=new System.Text.StringBuilder();
        void Flush()
        {
            var value=term.ToString().Trim();term.Clear();
            if(value.Length>0)tokens.Add(new(Kind.Text,value));
        }
        bool IsBoundary(int i)=>i<0||i>=text.Length||char.IsWhiteSpace(text[i])||text[i] is '(' or ')' or '"';
        bool explicitSyntax=false;
        for(int i=0;i<text.Length;)
        {
            if(text[i]=='"')
            {
                Flush();i++;
                var quoted=new System.Text.StringBuilder();bool closed=false;
                while(i<text.Length)
                {
                    if(text[i]!='"'){quoted.Append(text[i++]);continue;}
                    if(i+1<text.Length&&text[i+1]=='"'){quoted.Append('"');i+=2;continue;}
                    i++;closed=true;break;
                }
                if(!closed)return !explicitSyntax;
                tokens.Add(new(Kind.Text,quoted.ToString(),true));continue;
            }
            if(text[i] is '(' or ')')
            {
                Flush();tokens.Add(new(text[i++]=='('?Kind.Open:Kind.Close));continue;
            }
            bool found=false;
            if(IsBoundary(i-1))
            foreach(var op in new[]{("AND",Kind.And),("OR",Kind.Or),("NOT",Kind.Not)})
            {
                if(i+op.Item1.Length<=text.Length&&text.AsSpan(i,op.Item1.Length).SequenceEqual(op.Item1.AsSpan())&&IsBoundary(i+op.Item1.Length))
                {
                    Flush();tokens.Add(new(op.Item2));explicitSyntax=true;i+=op.Item1.Length;found=true;break;
                }
            }
            if(!found)term.Append(text[i++]);
        }
        Flush();
        if(!explicitSyntax)return true;
        int pos=0,depth=0;
        if(tokens.Count>256)return false;
        Func<Func<string,bool,bool>,bool>? Atom()
        {
            if(pos>=tokens.Count||++depth>64)return null;
            var t=tokens[pos++];Func<Func<string,bool,bool>,bool>? result;
            if(t.Kind==Kind.Not){var child=Atom();result=child is null?null:m=>!child(m);}
            else if(t.Kind==Kind.Open)
            {
                result=Or();
                if(pos>=tokens.Count||tokens[pos++].Kind!=Kind.Close)result=null;
            }
            else result=t.Kind==Kind.Text&&t.Text.Length>0?m=>m(t.Text,t.Quoted):null;
            depth--;return result;
        }
        Func<Func<string,bool,bool>,bool>? And()
        {
            var left=Atom();
            while(left is not null&&pos<tokens.Count&&tokens[pos].Kind==Kind.And)
            {
                pos++;var right=Atom();if(right is null)return null;
                var a=left;left=m=>a(m)&&right(m);
            }
            return left;
        }
        Func<Func<string,bool,bool>,bool>? Or()
        {
            var left=And();
            while(left is not null&&pos<tokens.Count&&tokens[pos].Kind==Kind.Or)
            {
                pos++;var right=And();if(right is null)return null;
                var a=left;left=m=>a(m)||right(m);
            }
            return left;
        }
        var root=Or();
        if(root is null||pos!=tokens.Count)return false;
        expression=new(root);return true;
    }
}
