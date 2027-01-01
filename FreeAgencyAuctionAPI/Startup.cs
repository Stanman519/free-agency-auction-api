using FreeAgencyAuctionAPI.Hub;
using FreeAgencyAuctionAPI.MultiSportDraft;
using FreeAgencyAuctionAPI.Repos;
using FreeAgencyAuctionAPI.Services;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.OpenApi.Models;
using RestEase;
using StreamChat.Clients;

namespace FreeAgencyAuctionAPI
{
    public class Startup
    {
        public IConfiguration Configuration;
        
        public Startup(IConfiguration configuration)
        {
            Configuration = configuration;
            
        }
        
        
        public void ConfigureServices(IServiceCollection services)
        {
            Utils.InitSeasonFromConfiguration(Configuration);
            var appConfig = new AppConfig();
            Configuration.Bind(appConfig);
            services.Configure<AppConfig>(Configuration);
            var streamFactory = new StreamClientFactory(appConfig.StreamClient.StreamKey, appConfig.StreamClient.StreamPassword);
            services.AddCors(c =>
            {
                c.AddPolicy("AllowSpecificOrigin",
                    options => options.WithOrigins(
                            "http://localhost:3000", 
                            "https://localhost:3000", 
                            "http://localhost:8080", 
                            "https://localhost:8080",
                            "https://stanfan.net",
                            "https://www.stanfan.net",
                            "https://fanpools.net",
                            "https://www.fanpools.net")
                        .AllowAnyMethod()
                        .AllowAnyHeader()
                        .AllowCredentials()
                        .SetIsOriginAllowedToAllowWildcardSubdomains());

            });
            services.AddSignalR();
            services.AddControllers(options => options.Filters.Add<Filters.DemoWriteGuardFilter>())
                .AddNewtonsoftJson(options => options.SerializerSettings.ReferenceLoopHandling = Newtonsoft.Json.ReferenceLoopHandling.Ignore);
            services.AddSwaggerGen(c =>
            {
                c.AddSecurityDefinition("Bearer", new OpenApiSecurityScheme
                {
                    Name = "Authorization",
                    Type = SecuritySchemeType.Http,
                    Scheme = "bearer",
                    BearerFormat = "JWT",
                    In = ParameterLocation.Header,
                    Description = "Enter JWT token"
                });
                c.AddSecurityRequirement(new OpenApiSecurityRequirement
                {
                    {
                        new OpenApiSecurityScheme
                        {
                            Reference = new OpenApiReference
                            {
                                Type = ReferenceType.SecurityScheme,
                                Id = "Bearer"
                            }
                        },
                        System.Array.Empty<string>()
                    }
                });
            });
            var gmBot = RestClient.For<IGMBot>($"{Configuration["ServiceUrls:BotApi"]}/Bot");
            gmBot.ApiKey = Configuration["AdminApiKey"];
            services.AddSingleton(gmBot);
            var mflGlobal = RestClient.For<IGlobalMflApi>("https://api.myfantasyleague.com");
            mflGlobal.CommishCookie = appConfig.Mfl.CommishCookie;
            services.AddSingleton(mflGlobal);
            var leagueMfl = RestClient.For<IMflApi>("https://www49.myfantasyleague.com");
            leagueMfl.cookie = appConfig.Mfl.CommishCookie;
            services.AddSingleton(leagueMfl);
            services.AddSingleton(RestClient.For<ISharkApi>("https://www.fantasysharks.com/apps/Projections"));
            services.AddSingleton(RestClient.For<IEspnApi>("https://sports.core.api.espn.com/v2/sports/football/leagues/nfl"));
            services.AddSingleton(_ => streamFactory.GetMessageClient());
            services.AddSingleton(_ => streamFactory.GetUserClient());
            services.AddScoped<IPlayerService, PlayerService>();
            services.AddScoped<IHeadshotLoadingService, HeadshotLoadingService>();
            services.AddSingleton<IPlayerIdCsvSource, DynastyProcessCsvSource>();
            services.AddScoped<IPlayerSyncService, PlayerSyncService>();
            services.AddHttpClient<IAuth0UserInfoClient, Auth0UserInfoClient>(c =>
            {
                c.BaseAddress = new System.Uri($"https://{Configuration["Auth0:Domain"]}/");
                c.Timeout = System.TimeSpan.FromSeconds(10);
            });
            services.AddScoped<IOwnerService, OwnerService>();
            services.AddScoped<IMflService, MflService>();
            services.AddScoped<IBidLotService, BidLotService>();
            services.AddScoped<ILeagueService, LeagueService>();
            services.AddScoped<IPlayerRepo, PlayerRepo>();
            services.AddScoped<IOwnerRepo, OwnerRepo>();
            services.AddScoped<IBidLotRepo, BidLotRepo>();
            services.AddScoped<IHeadlineRepo, HeadlineRepo>();
            services.AddSingleton<AuctionFlagCache>();
            services.AddScoped<IHeadlineService, HeadlineService>();
            services.AddScoped<IOwnerQuoteRepo, OwnerQuoteRepo>();
            services.AddScoped<IConfidencePickValidationService, ConfidencePickValidationService>();
            services.AddScoped<IAdminAuthorizationService, AdminAuthorizationService>();
            services.AddAutoMapper(typeof(Startup));
           
            services.AddSingleton<IQueueService, InMemoryWinQueue>();
            services.AddSingleton<IWinProcessorService, WinProcessorService>();
            services.AddHostedService<WinProcessorBackgroundService>();

            // All-Sport Draft (docs/all-sport-draft-plan.md)
            services.AddScoped<IMsdNotifier, MsdNotifier>();
            services.AddScoped<IMsdDraftService, MsdDraftService>();
            services.AddScoped<IMsdPoolService, MsdPoolService>();
            services.AddScoped<IMsdResultsService, MsdResultsService>();
            // RemoveAllLoggers: the Odds API key rides in the query string; default HttpClient logging would print it
            services.AddHttpClient<IOddsFeedClient, OddsFeedClient>(c => c.Timeout = System.TimeSpan.FromSeconds(20)).RemoveAllLoggers();
            services.AddScoped<IMsdOddsService, MsdOddsService>();
            services.AddSingleton<DraftClockScheduler>();
            services.AddSingleton<IDraftClockScheduler>(sp => sp.GetRequiredService<DraftClockScheduler>());
            services.AddHostedService<DraftClockBackgroundService>();

            services.AddDbContext<AuctionContext>(
                options =>
                {
                    options.UseNpgsql(appConfig.SqlServerConnectionString);
                    options.UseLazyLoadingProxies();
                });

            var auth0Domain = Configuration["Auth0:Domain"];
            var auth0Audience = Configuration["Auth0:Audience"];
            services.AddAuthentication(JwtBearerDefaults.AuthenticationScheme)
                .AddJwtBearer(options =>
                {
                    options.Authority = $"https://{auth0Domain}/";
                    options.Audience = auth0Audience;
                });
        }

        // This method gets called by the runtime. Use this method to configure the HTTP request pipeline.
        public void Configure(IApplicationBuilder app, IWebHostEnvironment env)
        {
            if (env.IsDevelopment())
            {
                app.UseDeveloperExceptionPage();
            }
            app.UseCors("AllowSpecificOrigin");
            if (!env.IsDevelopment())
            {
                // After CORS so error responses still carry CORS headers.
                app.UseMiddleware<Filters.UnhandledExceptionMiddleware>();
            }
            app.UseHttpsRedirection();

            app.UseRouting();

            app.UseAuthentication();
            if (env.IsDevelopment())
            {
                app.UseSwagger();
                app.UseSwaggerUI(c => { c.SwaggerEndpoint("/swagger/v1/swagger.json", "Free Agency Auction"); });
            }
            app.UseAuthorization();

            app.UseEndpoints(endpoints =>
            {
                endpoints.MapControllers();
                endpoints.MapHub<AuctionHub>("/auction-hub");
                endpoints.MapHub<DraftHub>("/draft-hub");
            });


        }
    }
}