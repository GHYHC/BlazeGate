using Microsoft.Extensions.DependencyInjection;
using Microsoft.OpenApi;

namespace BlazeGate.JwtBearer
{
    public static class JwtSwaggerGenServiceCollectionExtensions
    {
        public static IServiceCollection AddJwtSwaggerGen(this IServiceCollection services)
        {
            services.AddSwaggerGen(c =>
            {
                c.AddSecurityDefinition("Bearer", new OpenApiSecurityScheme
                {
                    Description = "JWT Authorization header using the ****** Example: \"Authorization: ******\"",
                    Name = "Authorization",
                    In = ParameterLocation.Header,
                    Type = SecuritySchemeType.Http,
                    Scheme = "Bearer"
                });

                c.AddSecurityRequirement(document => new OpenApiSecurityRequirement
                {
                    [new OpenApiSecuritySchemeReference("Bearer", document)] = []
                });
            });

            return services;
        }
    }
}
