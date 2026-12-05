using System.Collections;
using System.Dynamic;
using System.Linq.Expressions;
using System.Reflection;
using System.Runtime.CompilerServices;
using DynamicExpresso;

namespace Fleans.Infrastructure;

/// <summary>
/// What a C# script, condition or mapping expression may not do (#1175). DynamicExpresso's own
/// reflection check lets an expression obtain a <see cref="Type"/>; once that object sits in the
/// dynamic <c>_context</c>, every later member access is bound at run time and unchecked. So a
/// compiled expression is refused when any node yields a reflection object or calls
/// <c>GetType</c>, statically or dynamically, and a script's variables must stay plain values.
/// </summary>
internal static class ExpressionSandbox
{
    /// <summary>Parses <paramref name="expression"/> and refuses it when it reaches for reflection.</summary>
    public static Lambda Parse(Interpreter interpreter, string expression, params Parameter[] parameters)
    {
        var lambda = interpreter.Parse(expression, parameters);
        new ReflectionGuard().Visit(lambda.Expression);
        return lambda;
    }

    /// <summary>
    /// Refuses variables that hold anything but plain values (text, numbers, dates, lists, objects)
    /// or more than <paramref name="maxChars"/> characters of text in all (#1181): a script that
    /// doubles a string in every statement is stopped before it exhausts the silo's memory.
    /// </summary>
    public static void EnsurePlainValues(ExpandoObject variables, long maxChars)
    {
        var budget = maxChars;
        Check(variables, "_context", ref budget, depth: 0);
    }

    private const int MaxDepth = 64;

    private static void Check(object? value, string path, ref long budget, int depth)
    {
        if (depth > MaxDepth)
            throw new InvalidOperationException($"Script variable '{path}' is nested deeper than {MaxDepth} levels.");

        switch (value)
        {
            case null or bool or char or sbyte or byte or short or ushort or int or uint or long or ulong
                or float or double or decimal or DateTime or DateTimeOffset or TimeSpan or Guid or Enum:
                Spend(ref budget, 8, path);
                return;
            case string text:
                Spend(ref budget, text.Length, path);
                return;
            case IDictionary<string, object?> dictionary:
                foreach (var (key, item) in dictionary)
                {
                    Spend(ref budget, key.Length, path);
                    Check(item, $"{path}.{key}", ref budget, depth + 1);
                }
                return;
            case IEnumerable items:
                foreach (var item in items)
                    Check(item, $"{path}[]", ref budget, depth + 1);
                return;
            default:
                throw new InvalidOperationException(
                    $"Script variable '{path}' holds a {value.GetType().Name}; variables may hold only text, numbers, booleans, dates, lists and objects.");
        }
    }

    private static void Spend(ref long budget, int cost, string path)
    {
        budget -= cost;
        if (budget < 0)
            throw new InvalidOperationException($"The script's variables grew past the size limit (at '{path}').");
    }

    private sealed class ReflectionGuard : ExpressionVisitor
    {
        public override Expression? Visit(Expression? node)
        {
            if (node is not null && IsReflection(node.Type))
                throw Refused();
            return base.Visit(node);
        }

        protected override Expression VisitMethodCall(MethodCallExpression node)
        {
            if (node.Method.Name == nameof(GetType))
                throw Refused();
            return base.VisitMethodCall(node);
        }

        // A static call with a dynamic argument (Math.Round(_context.x, 2)) is bound at run time:
        // an invocation of a call site's target whose receiver argument is the static type as a
        // constant, so the type shows up in the site's delegate type as well. That receiver is the
        // one Type an expression may contain, and only when the site's binder says the call is
        // static and no static method of that name returns a reflection object. The same shape
        // with typeof(X) as the receiver is an instance call on System.Type and stays refused.
        protected override Expression VisitInvocation(InvocationExpression node)
        {
            if (node.Arguments.Count < 2
                || node.Arguments[0] is not ConstantExpression { Value: CallSite site }
                || node.Arguments[1] is not ConstantExpression { Value: Type receiver })
                return base.VisitInvocation(node);

            if (!IsStaticCall(site.Binder) || !IsPlainStaticCall(receiver, MemberName(site.Binder)))
                throw Refused();

            for (var i = 2; i < node.Arguments.Count; i++)
                Visit(node.Arguments[i]);
            return node;
        }

        private static bool IsPlainStaticCall(Type receiver, string? name)
        {
            if (name is null or nameof(GetType) || IsReflection(receiver))
                return false;

            var statics = receiver.GetMethods(BindingFlags.Public | BindingFlags.Static | BindingFlags.FlattenHierarchy)
                .Where(m => m.Name == name).ToList();
            return statics.Count > 0 && !statics.Any(m => IsReflection(m.ReturnType));
        }

        // DynamicExpresso compiles a member access on a dynamic value to an invocation of a
        // call site's target; the member's name is on the site's binder.
        protected override Expression VisitConstant(ConstantExpression node)
        {
            if (node.Value is CallSite site && MemberName(site.Binder) == nameof(GetType))
                throw Refused();
            return base.VisitConstant(node);
        }

        // DynamicExpresso 2.19 binds late with its own internal binders (LateInvokeMethodCallSiteBinder,
        // LateGetMemberCallSiteBinder), which keep the name and the static flag in private fields.
        // A binder without those fields has no name and is never a static call, so an upgrade
        // that renames them refuses late-bound static calls instead of letting more through.
        private static string? MemberName(CallSiteBinder? binder) => binder switch
        {
            null => null,
            InvokeMemberBinder b => b.Name,
            GetMemberBinder b => b.Name,
            SetMemberBinder b => b.Name,
            _ => Field(binder, "_methodName") as string ?? Field(binder, "_propertyOrFieldName") as string,
        };

        private static bool IsStaticCall(CallSiteBinder? binder) =>
            binder is not null && Field(binder, "_isStatic") is true;

        private static object? Field(CallSiteBinder binder, string name) =>
            binder.GetType().GetField(name, BindingFlags.Instance | BindingFlags.NonPublic)?.GetValue(binder);

        private static bool IsReflection(Type type) =>
            typeof(Type).IsAssignableFrom(type)
            || typeof(MemberInfo).IsAssignableFrom(type)
            || typeof(Assembly).IsAssignableFrom(type)
            || typeof(Module).IsAssignableFrom(type)
            || type.Namespace?.StartsWith("System.Reflection", StringComparison.Ordinal) == true
            || (type.HasElementType && IsReflection(type.GetElementType()!))
            || (type.IsGenericType && type.GetGenericArguments().Any(IsReflection));

        private static InvalidOperationException Refused() =>
            new("Reflection is not allowed in expressions: GetType, typeof and reflection objects are refused.");
    }
}
