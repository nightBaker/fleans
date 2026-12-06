using Fleans.Application.Conditions;
using Fleans.Domain;
using Fleans.Application.Scripts;
using Fleans.Application.Bpmn;
using Fleans.Infrastructure.Bpmn;
using Fleans.Infrastructure.Conditions;
using Fleans.Infrastructure.Expressions;
using Fleans.Infrastructure.Scripts;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;

namespace Fleans.Infrastructure
{
    public static class InfrastructureDependencyInjection
    {
        public static void AddInfrastructure(this IServiceCollection services)
        {
            // Fleans:Expressions (#1181). Bound when the host has configuration; plain service
            // collections (tests) get the defaults.
            services.AddOptions<ExpressionIsolationOptions>()
                .Configure<IServiceProvider>((o, sp) =>
                    sp.GetService<IConfiguration>()?.GetSection(ExpressionIsolationOptions.SectionName).Bind(o));

            services.AddSingleton<DynamicExpressoConditionExpressionEvaluator>();
            services.AddSingleton<DynamicExpressoMappingExpressionEvaluator>();
            services.AddSingleton<DynamicExpressoScriptExpressionExecutor>();
            services.AddSingleton<ExpressionHostPool>();
            services.AddSingleton<IsolatedConditionExpressionEvaluator>();
            services.AddSingleton<IsolatedMappingExpressionEvaluator>();
            services.AddSingleton<IsolatedScriptExpressionExecutor>();

            services.AddSingleton<IConditionExpressionEvaluator>(sp => Isolated(sp)
                ? sp.GetRequiredService<IsolatedConditionExpressionEvaluator>()
                : sp.GetRequiredService<DynamicExpressoConditionExpressionEvaluator>());
            services.AddSingleton<IMappingExpressionEvaluator>(sp => Isolated(sp)
                ? sp.GetRequiredService<IsolatedMappingExpressionEvaluator>()
                : sp.GetRequiredService<DynamicExpressoMappingExpressionEvaluator>());
            services.AddSingleton<IScriptExpressionExecutor>(sp => Isolated(sp)
                ? sp.GetRequiredService<IsolatedScriptExpressionExecutor>()
                : sp.GetRequiredService<DynamicExpressoScriptExpressionExecutor>());
            services.AddSingleton<IBpmnConverter, BpmnConverter>();
        }

        private static bool Isolated(IServiceProvider sp) =>
            sp.GetRequiredService<IOptions<ExpressionIsolationOptions>>().Value.Isolation == ExpressionIsolation.Process;
    }
}
