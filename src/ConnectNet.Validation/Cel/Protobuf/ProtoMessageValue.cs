using System;
using System.Collections;
using ConnectNet.Validation.Cel.Runtime;
using Google.Protobuf;
using Google.Protobuf.Reflection;

namespace ConnectNet.Validation.Cel.Protobuf;

/// <summary>
/// A protobuf message as a CEL value. A field is converted the first time it is selected and
/// the result is kept: converting a repeated, map, bytes or <c>Any</c> field takes time
/// proportional to its size, and a rule may select one field as often as the message has
/// items, as <c>this.counts.all(k, this.counts[k] > 0)</c> does.
/// </summary>
internal sealed class ProtoMessageValue : MessageValue
{
    // The fields selected so far, newest first: a rule names few of them. The value that
    // stands for a rule message is read by every validation at once, and a lost update there
    // only converts a field again.
    private volatile Selected? _selected;

    public ProtoMessageValue(ProtoTypeProvider provider, IMessage message)
    {
        Provider = provider;
        Message = message;
    }

    public ProtoTypeProvider Provider { get; }

    public IMessage Message { get; }

    public MessageDescriptor Descriptor => Message.Descriptor;

    public override string TypeName => Message.Descriptor.FullName;

    public override CelValue GetField(string name)
    {
        var field = Provider.FindField(Descriptor, name);
        if (field == null)
            return new ErrorValue("no such field '" + name + "'");
        for (var selected = _selected; selected != null; selected = selected.Next)
        {
            if (ReferenceEquals(selected.Field, field))
                return selected.Value;
        }
        var value = ProtoValues.FieldToCel(Provider, Message, field);
        _selected = new Selected(field, value, _selected);
        return value;
    }

    public override CelValue HasField(string name)
    {
        var field = Provider.FindField(Descriptor, name);
        if (field == null)
            return new ErrorValue("no such field '" + name + "'");
        return BoolValue.Of(ProtoValues.IsSet(Message, field));
    }

    public override bool EqualsValue(CelValue other, EvalBudget budget) =>
        other is ProtoMessageValue m && ProtoEquality.Equal(Provider, Message, m.Message, budget);

    public override string ToString() => TypeName + "{" + Message + "}";

    private sealed class Selected
    {
        public Selected(FieldDescriptor field, CelValue value, Selected? next)
        {
            Field = field;
            Value = value;
            Next = next;
        }

        public FieldDescriptor Field { get; }

        public CelValue Value { get; }

        public Selected? Next { get; }
    }
}

/// <summary>
/// Protobuf message equality as CEL defines it: same type, same set fields, IEEE doubles
/// (NaN never equal), unpacked <c>Any</c> comparison, repeated in order and maps unordered.
/// Messages nested deeper than <see cref="ProtoValues.MaxNestingDepth"/> are not compared:
/// reaching them fails the evaluation. What the comparison reads is charged to the budget: each
/// field and each item of a repeated or map field it gets to, the text or bytes two values of
/// one length share, a string key it looks up, and the bytes of an <c>Any</c> it has to unpack.
/// </summary>
internal static class ProtoEquality
{
    public static bool Equal(ProtoTypeProvider provider, IMessage x, IMessage y, EvalBudget budget) =>
        Equal(provider, x, y, depth: 0, budget);

    /// <param name="depth">How many messages <paramref name="x"/> and <paramref name="y"/> are nested in, an unpacked <c>Any</c> counting as one.</param>
    private static bool Equal(ProtoTypeProvider provider, IMessage x, IMessage y, int depth, EvalBudget budget)
    {
        if (ReferenceEquals(x, y)) return true;
        if (x.Descriptor != y.Descriptor) return false;
        if (depth > ProtoValues.MaxNestingDepth)
            throw new CelEvaluationException("message nesting exceeds limit (" + ProtoValues.MaxNestingDepth + ")");

        if (x is Google.Protobuf.WellKnownTypes.Any ax && y is Google.Protobuf.WellKnownTypes.Any ay)
        {
            if (!ScalarEqual(ax.TypeUrl, ay.TypeUrl, budget)) return false;
            if (ScalarEqual(ax.Value, ay.Value, budget)) return true;
            budget.Consume((long)ax.Value.Length + ay.Value.Length);
            var ux = ProtoValues.TryUnpack(provider, ax);
            var uy = ProtoValues.TryUnpack(provider, ay);
            return ux != null && uy != null && Equal(provider, ux, uy, depth + 1, budget);
        }

        foreach (var field in AllFields(provider, x.Descriptor))
        {
            budget.Consume(1);
            bool setX = ProtoValues.IsSet(x, field);
            bool setY = ProtoValues.IsSet(y, field);
            if (setX != setY) return false;
            if (!setX) continue;
            if (!FieldEqual(provider, field, field.Accessor.GetValue(x), field.Accessor.GetValue(y), depth, budget))
                return false;
        }
        return true;
    }

    private static System.Collections.Generic.IEnumerable<FieldDescriptor> AllFields(ProtoTypeProvider provider, MessageDescriptor d)
    {
        foreach (var f in d.Fields.InDeclarationOrder())
            yield return f;
        foreach (var ext in provider.ExtensionsOf(d))
            yield return ext;
    }

    private static bool FieldEqual(ProtoTypeProvider provider, FieldDescriptor field, object? x, object? y, int depth, EvalBudget budget)
    {
        if (field.IsMap)
        {
            var mx = (IDictionary)x!;
            var my = (IDictionary)y!;
            if (mx.Count != my.Count) return false;
            var valueField = field.MessageType.FindFieldByNumber(2);
            foreach (DictionaryEntry entry in mx)
            {
                // Looking a string key up reads it.
                budget.Consume(entry.Key is string key ? 1 + (long)key.Length : 1);
                if (!my.Contains(entry.Key)) return false;
                if (!ValueEqual(provider, valueField, entry.Value, my[entry.Key], depth, budget)) return false;
            }
            return true;
        }
        if (field.IsRepeated)
        {
            var lx = (IList)x!;
            var ly = (IList)y!;
            if (lx.Count != ly.Count) return false;
            for (int i = 0; i < lx.Count; i++)
            {
                budget.Consume(1);
                if (!ValueEqual(provider, field, lx[i], ly[i], depth, budget)) return false;
            }
            return true;
        }
        return ValueEqual(provider, field, x, y, depth, budget);
    }

    private static bool ValueEqual(ProtoTypeProvider provider, FieldDescriptor field, object? x, object? y, int depth, EvalBudget budget)
    {
        if (x == null || y == null) return x == null && y == null;
        switch (field.FieldType)
        {
            case FieldType.Message:
            case FieldType.Group:
                if (x is IMessage mx && y is IMessage my)
                    return Equal(provider, mx, my, depth + 1, budget);
                // Wrapper-typed fields are represented by nullable primitives.
                return ScalarEqual(x, y, budget);
            case FieldType.Double:
                return (double)x == (double)y;
            case FieldType.Float:
                return (float)x == (float)y;
            default:
                return ScalarEqual(x, y, budget);
        }
    }

    /// <summary>Equality of two scalars as an accessor returns them.</summary>
    private static bool ScalarEqual(object x, object y, EvalBudget budget)
    {
        switch (x)
        {
            case string sx when y is string sy:
                return Charged.Equal<char>(sx, sy, budget);
            case ByteString bx when y is ByteString by:
                return Charged.Equal(bx.Span, by.Span, budget);
            default:
                return x.Equals(y);
        }
    }
}
