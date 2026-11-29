using System.Diagnostics.CodeAnalysis;
using AdamE.AppNav.Routing;

namespace AdamE.AppNav.Tests;

public sealed class RouteTableTests
{
    [Fact]
    public void EnumFlagsCodecMatchesAndFormatsNamedCombinations()
    {
        var table = RouteTable.Create(routes => routes
            .AddEnumValueCodec<RoutePermission>()
            .MapRoute<PermissionRoute>("/permissions/{permissions}"));
        var route = new PermissionRoute(RoutePermission.Read | RoutePermission.Write);

        Assert.Equal(route, table.Match(new Uri("/permissions/read,write", UriKind.Relative)).Route);
        Assert.Equal("/permissions/Read%2C%20Write", table.Format(route));
        Assert.Equal(route, table.Match(new Uri(table.Format(route), UriKind.Relative)).Route);
    }

    [Theory]
    [InlineData("4")]
    [InlineData("3")]
    [InlineData("Read,unknown")]
    [InlineData("Read,2")]
    [InlineData("Read,")]
    [InlineData("%20Read,Write")]
    public void EnumFlagsCodecRejectsInvalidUriValues(string value)
    {
        var table = RouteTable.Create(routes => routes
            .AddEnumValueCodec<RoutePermission>()
            .MapRoute<PermissionRoute>("/permissions/{permissions}"));

        var match = table.Match(new Uri($"/permissions/{value}", UriKind.Relative));

        Assert.False(match.IsSuccess);
        Assert.Equal("route.value.invalid", Assert.Single(match.Diagnostics).Code);
    }

    [Fact]
    public void EnumCodecsRejectFormattingValuesOutsideTheirContracts()
    {
        var table = RouteTable.Create(routes => routes
            .AddEnumValueCodec<RoutePermission>()
            .AddEnumValueCodec<SimpleStatus>()
            .MapRoute<PermissionRoute>("/permissions/{permissions}")
            .MapRoute<StatusRoute>("/status/{status}"));

        Assert.Throws<FormatException>(() => table.Format(new PermissionRoute((RoutePermission)4)));
        Assert.Throws<FormatException>(() => table.Format(new StatusRoute((SimpleStatus)2)));
    }

    [Fact]
    public void AddModuleAddsRouteDefinitionsAndReturnsBuilder()
    {
        var module = new ModuleRoutes();
        RouteTableBuilder? returned = null;

        var table = RouteTable.Create(routes =>
        {
            returned = routes.AddModule(module);
        });

        var result = table.Match(new Uri("/modules/northwind", UriKind.Relative));

        Assert.NotNull(returned);
        Assert.Equal(new ModuleRoute("northwind"), result.Route);
    }

    [Fact]
    public void MatchParsesTypedPathAndQueryValues()
    {
        var table = TestRoutes.CreateTable();

        var result = table.Match(new Uri("https://example.com/stores/northwind/products/123?variant=blue&promo=spring"));

        Assert.True(result.IsSuccess);
        var route = Assert.IsType<TestRoutes.ProductDetailRoute>(result.Route);
        Assert.Equal("northwind", route.StoreId);
        Assert.Equal(123, route.ProductId);
        Assert.Equal("blue", route.Variant);
        Assert.Equal("spring", route.Promo);
    }

    [Fact]
    public void MatchIgnoresFragmentForRelativeUriWithoutQuery()
    {
        var table = TestRoutes.CreateTable();

        var result = table.Match(new Uri("/stores/northwind#details", UriKind.Relative));

        Assert.True(result.IsSuccess);
        Assert.Equal(new TestRoutes.StoreRoute("northwind"), result.Route);
    }

    [Fact]
    public void MatchIgnoresFragmentForRelativeUriWithQuery()
    {
        var table = TestRoutes.CreateTable();

        var result = table.Match(new Uri("/stores/northwind/products/123?variant=blue&promo=spring#details", UriKind.Relative));

        Assert.True(result.IsSuccess);
        var route = Assert.IsType<TestRoutes.ProductDetailRoute>(result.Route);
        Assert.Equal("northwind", route.StoreId);
        Assert.Equal(123, route.ProductId);
        Assert.Equal("blue", route.Variant);
        Assert.Equal("spring", route.Promo);
    }

    [Fact]
    public void FormatRoundTripsTypedRoute()
    {
        var table = TestRoutes.CreateTable();
        var route = new TestRoutes.ProductDetailRoute("northwind", 123, "blue", "spring");

        var formatted = table.Format(route);
        var matched = table.Match(new Uri(formatted, UriKind.Relative));

        Assert.Equal("/stores/northwind/products/123?variant=blue&promo=spring", formatted);
        Assert.Equal(route, matched.Route);
    }

    [Theory]
    [InlineData("/files/a%2Fb", "/files/a%2Fb")]
    [InlineData("/files/a b", "/files/a%20b")]
    [InlineData("/files/a%252Fb", "/files/a%252Fb")]
    public void FormatCanonicalizesLiteralSegments(string value, string expected)
    {
        RouteTemplate template = RouteTemplate.Parse(value);

        string formatted = template.Format(new Dictionary<string, string>());

        Assert.Equal(expected, formatted);
        Assert.NotNull(template.Match(formatted));
    }

    [Fact]
    public void FormatPrefersMostSpecificFormatterForDerivedRoute()
    {
        var table = RouteTable.Create(routes => routes
            .Map("/base", _ => new BasePolymorphicRoute())
            .Map("/derived", _ => new DerivedPolymorphicRoute()));

        Assert.Equal("/derived", table.Format(new DerivedPolymorphicRoute()));
    }

    [Fact]
    public void FormatFallsBackToBaseFormatterWhenDerivedFormatterIsMissing()
    {
        var table = RouteTable.Create(routes => routes
            .Map("/base", _ => new BasePolymorphicRoute()));

        Assert.Equal("/base", table.Format(new DerivedPolymorphicRoute()));
    }

    [Fact]
    public void MatchFailureDoesNotCreateHostState()
    {
        var table = TestRoutes.CreateTable();

        var result = table.Match(new Uri("https://example.com/app?tab=catalog&id=123"));

        Assert.False(result.IsSuccess);
        Assert.Null(result.Route);
        Assert.Contains(result.Diagnostics, diagnostic => diagnostic.Code == "route.not_matched");
        Assert.Contains(result.Diagnostics, diagnostic => diagnostic.Data.ContainsKey("path"));
    }

    [Fact]
    public void ConstrainedPathParamsRejectInvalidValues()
    {
        var table = TestRoutes.CreateTable();

        var result = table.Match(new Uri("https://example.com/stores/northwind/products/not-a-number"));

        Assert.False(result.IsSuccess);
        Assert.Contains(result.Diagnostics, diagnostic => diagnostic.Code == "route.not_matched");
    }

    [Theory]
    [InlineData("/values/42", "/values/{value:int}")]
    [InlineData("/values/9223372036854775807", "/values/{value:long}")]
    [InlineData("/values/6f9619ff-8b86-d011-b42d-00cf4fc964ff", "/values/{value:guid}")]
    [InlineData("/values/true", "/values/{value:bool}")]
    [InlineData("/values/19.95", "/values/{value:decimal}")]
    [InlineData("/values/Northwind", "/values/{value:alpha}")]
    [InlineData("/values/00000000000000000000000000000001", "/values/{value:int}")]
    [InlineData("/values/00000000000000000000000000000001", "/values/{value:long}")]
    [InlineData("/values/00000000000000000000000000000001", "/values/{value:decimal}")]
    [InlineData("/values/00000000000000000000000000000001", "/values/{value:guid}")]
    public void BuiltInConstraintsAcceptMatchingValues(string path, string template)
    {
        var table = RouteTable.Create(routes => routes.Map(
            template,
            match => new ValueRoute(match.Path("value")),
            format => format.PathParam("value", route => route.Value)));

        var route = Assert.IsType<ValueRoute>(table.Match(new Uri(path, UriKind.Relative)).Route);

        Assert.Equal(path["/values/".Length..], route.Value);
        Assert.Equal(path, table.Format(route));
    }

    [Fact]
    public void OptionalTrailingPathParamsCanBeOmittedOrPresent()
    {
        var table = RouteTable.Create(routes => routes.Map(
            "/stores/{storeId}/catalog/{category?}",
            match => new CatalogCategoryRoute(match.Path("storeId"), match.PathOptional("category")),
            format => format
                .PathParam("storeId", route => route.StoreId)
                .PathParam("category", route => route.Category)));

        var withoutCategory = table.Match(new Uri("/stores/northwind/catalog", UriKind.Relative));
        var withCategory = table.Match(new Uri("/stores/northwind/catalog/widgets", UriKind.Relative));

        Assert.Equal(new CatalogCategoryRoute("northwind", null), withoutCategory.Route);
        Assert.Equal(new CatalogCategoryRoute("northwind", "widgets"), withCategory.Route);
        Assert.Equal("/stores/northwind/catalog", table.Format(new CatalogCategoryRoute("northwind", null)));
        Assert.Equal("/stores/northwind/catalog/widgets", table.Format(new CatalogCategoryRoute("northwind", "widgets")));
    }

    [Theory]
    [InlineData("/products/{productId:int?}")]
    [InlineData("/products/{productId?:int}")]
    public void ConstrainedOptionalPathParamsCanBeOmittedOrPresent(string template)
    {
        var table = RouteTable.Create(routes => routes.Map(
            template,
            match => new OptionalProductRoute(match.PathOptional<int>("productId")),
            format => format.PathParam("productId", route => route.ProductId)));

        Assert.Equal(new OptionalProductRoute(null), table.Match(new Uri("/products", UriKind.Relative)).Route);
        Assert.Equal(new OptionalProductRoute(123), table.Match(new Uri("/products/123", UriKind.Relative)).Route);
        Assert.False(table.Match(new Uri("/products/not-a-number", UriKind.Relative)).IsSuccess);
        Assert.Equal("/products", table.Format(new OptionalProductRoute(null)));
        Assert.Equal("/products/123", table.Format(new OptionalProductRoute(123)));
    }

    [Fact]
    public void RouteTemplateFormatRejectsPathDataAfterTheFirstMissingOptionalParameter()
    {
        RouteTemplate template = RouteTemplate.Parse("/reports/{year?}/{month?}");

        var exception = Assert.Throws<InvalidOperationException>(() => template.Format(
            new Dictionary<string, string> { ["month"] = "august" }));

        Assert.Equal(
            "Route template '/reports/{year?}/{month?}' cannot format path parameter 'month' " +
            "because optional path parameter 'year' was omitted.",
            exception.Message);
    }

    [Fact]
    public void RouteTemplateFormatRejectsNonemptyCatchAllAfterAnOptionalHole()
    {
        RouteTemplate template = RouteTemplate.Parse("/reports/{year?}/{*path}");

        var exception = Assert.Throws<InvalidOperationException>(() => template.Format(
            new Dictionary<string, string> { ["path"] = "monthly/august" }));

        Assert.Equal(
            "Route template '/reports/{year?}/{*path}' cannot format path parameter 'path' " +
            "because optional path parameter 'year' was omitted.",
            exception.Message);
        Assert.Equal(
            "/reports",
            template.Format(new Dictionary<string, string> { ["path"] = "///" }));
    }

    [Fact]
    public void RouteTemplateFormatPreservesContiguousOptionalPrefixesAndRoundTrips()
    {
        RouteTemplate template = RouteTemplate.Parse("/reports/{year?}/{month?}/{*path}");
        IReadOnlyDictionary<string, string>[] values =
        [
            new Dictionary<string, string>(),
            new Dictionary<string, string> { ["year"] = "2026" },
            new Dictionary<string, string> { ["year"] = "2026", ["month"] = "august" },
            new Dictionary<string, string>
            {
                ["year"] = "2026",
                ["month"] = "august",
                ["path"] = "daily/30"
            }
        ];

        foreach (IReadOnlyDictionary<string, string> pathValues in values)
        {
            string path = template.Format(pathValues);
            IReadOnlyDictionary<string, string> matched = Assert.IsAssignableFrom<IReadOnlyDictionary<string, string>>(
                template.Match(path));

            Assert.Equal(path, template.Format(matched));
        }
    }

    [Fact]
    public void ExplicitRouteBinderRejectsAnOptionalPathHole()
    {
        var table = RouteTable.Create(routes => routes.Map(
            "/reports/{year?}/{month?}",
            match => new OptionalReportRoute(match.PathOptional("year"), match.PathOptional("month")),
            format => format
                .PathParam("year", route => route.Year)
                .PathParam("month", route => route.Month)));

        var exception = Assert.Throws<InvalidOperationException>(() =>
            table.Format(new OptionalReportRoute(null, "august")));

        Assert.Contains("/reports/{year?}/{month?}", exception.Message, StringComparison.Ordinal);
        Assert.Contains("year", exception.Message, StringComparison.Ordinal);
        Assert.Contains("month", exception.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void ConventionRouteBinderRejectsAnOptionalPathHole()
    {
        var table = RouteTable.Create(routes => routes.MapRoute<OptionalReportRoute>(
            "/reports/{year?}/{month?}"));

        var exception = Assert.Throws<InvalidOperationException>(() =>
            table.Format(new OptionalReportRoute(null, "august")));

        Assert.Contains("/reports/{year?}/{month?}", exception.Message, StringComparison.Ordinal);
        Assert.Contains("year", exception.Message, StringComparison.Ordinal);
        Assert.Contains("month", exception.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void ConstrainedOptionalRoutesBeatUnconstrainedRequiredRoutes()
    {
        var table = RouteTable.Create(routes => routes
            .Map(
                "/products/{slug}",
                match => new ProductSlugRoute(match.Path("slug")),
                format => format.PathParam("slug", route => route.Slug))
            .Map(
                "/products/{productId:int?}",
                match => new OptionalProductRoute(match.PathOptional<int>("productId")),
                format => format.PathParam("productId", route => route.ProductId)));

        Assert.Equal(new OptionalProductRoute(123), table.Match(new Uri("/products/123", UriKind.Relative)).Route);
        Assert.Equal(new ProductSlugRoute("abc"), table.Match(new Uri("/products/abc", UriKind.Relative)).Route);
        Assert.Equal(new OptionalProductRoute(null), table.Match(new Uri("/products", UriKind.Relative)).Route);
    }

    [Theory]
    [InlineData("/docs/{path}/posts", ".")]
    [InlineData("/docs/{path}/posts", "..")]
    [InlineData("/docs/{path?}", "..")]
    [InlineData("/docs/{*path}", "./first")]
    [InlineData("/docs/{*path}", "a/../b")]
    [InlineData("/docs/{*path}", "last/.")]
    public void FormatRejectsDotSegments(string template, string path)
    {
        var table = RouteTable.Create(routes => routes.Map(
            template,
            match => new DocsRoute(match.Path("path")),
            format => format.PathParam("path", route => route.Path)));
        var route = new DocsRoute(path);

        Assert.Throws<InvalidOperationException>(() => table.Format(route));
        Assert.Throws<InvalidOperationException>(() => table.FormatUri(route, new Uri("myapp://app/")));
    }

    [Theory]
    [InlineData("/docs/{path}", "/docs/.", UriKind.Relative)]
    [InlineData("/docs/{path}", "/docs/%2E%2E", UriKind.Relative)]
    [InlineData("/docs/{path?}", "/docs/.%2e", UriKind.Relative)]
    [InlineData("/docs/{*path}", "/docs/a/../b", UriKind.Relative)]
    [InlineData("/docs/{*path}", "/docs/a%2F.%2fb", UriKind.Relative)]
    [InlineData("/docs/{*path}", "https://app.example/docs/a%2F..%2Fb", UriKind.Absolute)]
    [InlineData("/docs/{*path}", "myapp://app/docs/a%2F%2e%2E%2Fb", UriKind.Absolute)]
    public void MatchRejectsDotSegments(string template, string path, UriKind uriKind)
    {
        var table = RouteTable.Create(routes => routes.Map(
            template,
            match => new DocsRoute(match.Path("path")),
            format => format.PathParam("path", route => route.Path)));
        var uri = new Uri(path, uriKind);

        RouteMatchResult result = table.Match(uri);

        Assert.False(result.IsSuccess);
        Assert.Contains(result.Diagnostics, diagnostic => diagnostic.Code == "route.not_matched");
        Assert.Null(RouteTemplate.Parse(template).Match(uri.IsAbsoluteUri ? uri.AbsolutePath : path));
    }

    [Theory]
    [InlineData(".")]
    [InlineData("..")]
    [InlineData("%2e")]
    [InlineData("%2E%2e")]
    [InlineData(".%2E")]
    public void RegistrationRejectsLiteralDotSegments(string literal)
    {
        Assert.Throws<ArgumentException>(() => RouteTable.Create(routes => routes.Map(
            $"/docs/{literal}/posts", _ => new DocsIndexRoute())));
    }

    [Theory]
    [InlineData("/%2ewell-known/{path}", "v1.2")]
    [InlineData("/docs/{path}", "%2E%2E")]
    [InlineData("/docs/{path}", "a/../b")]
    [InlineData("/docs/{*path}", ".well-known/.../v1.2")]
    [InlineData("/docs/{*path}", "a/%2E%2E/b")]
    public void DottedNamesRoundTripThroughAbsoluteUris(string template, string path)
    {
        var table = RouteTable.Create(routes => routes.Map(
            template,
            match => new DocsRoute(match.Path("path")),
            format => format.PathParam("path", route => route.Path)));
        var route = new DocsRoute(path);

        Assert.Equal(route, table.Match(table.FormatUri(route, new Uri("myapp://app/"))).Route);
    }

    [Fact]
    public void CatchAllPathParamsCaptureAndFormatRemainingPath()
    {
        var table = RouteTable.Create(routes => routes.Map(
            "/docs/{*path}",
            match => new DocsRoute(match.Path("path")),
            format => format.PathParam("path", route => route.Path)));

        Assert.Equal(new DocsRoute(""), table.Match(new Uri("/docs", UriKind.Relative)).Route);
        var result = table.Match(new Uri("/docs/guides/install", UriKind.Relative));

        Assert.Equal(new DocsRoute("guides/install"), result.Route);
        Assert.Equal("/docs/guides/install", table.Format(new DocsRoute("guides/install")));
    }

    [Theory]
    [InlineData("/docs/a%2Fb/c", UriKind.Relative)]
    [InlineData("https://app.example/docs/a/b%2fc", UriKind.Absolute)]
    [InlineData("/docs/%2F", UriKind.Relative)]
    public void CatchAllRejectsSlashesEncodedWithinCapturedSegments(string input, UriKind kind)
    {
        var table = RouteTable.Create(routes => routes.Map(
            "/docs/{*path}",
            match => new DocsRoute(match.Path("path")),
            format => format.PathParam("path", route => route.Path)));

        RouteMatchResult result = table.Match(new Uri(input, kind));

        Assert.False(result.IsSuccess);
        Assert.Contains(result.Diagnostics, diagnostic => diagnostic.Code == "route.not_matched");
    }

    [Theory]
    [InlineData("/docs/a/b/c", "a/b/c")]
    [InlineData("/docs/a%252Fb/c", "a%2Fb/c")]
    public void CatchAllRoundTripsSeparatorsAndLiteralPercentEscapes(string path, string value)
    {
        var table = RouteTable.Create(routes => routes.Map(
            "/docs/{*path}",
            match => new DocsRoute(match.Path("path")),
            format => format.PathParam("path", route => route.Path)));

        var route = Assert.IsType<DocsRoute>(table.Match(new Uri(path, UriKind.Relative)).Route);

        Assert.Equal(value, route.Path);
        Assert.Equal(path, table.Format(route));
    }

    [Fact]
    public void CatchAllAllowsEncodedSlashesInPrecedingParameters()
    {
        var template = RouteTemplate.Parse("/docs/{id}/{*path}");
        var values = Assert.IsAssignableFrom<IReadOnlyDictionary<string, string>>(
            template.Match("/docs/a%2Fb/c/d"));

        Assert.Equal("a/b", values["id"]);
        Assert.Equal("c/d", values["path"]);
        Assert.Equal("/docs/a%2Fb/c/d", template.Format(values));
    }

    [Fact]
    public void RepeatedQueryParamsCanBeReadAndFormatted()
    {
        var table = RouteTable.Create(routes => routes.Map(
            "/search",
            match => new SearchRoute(match.Query("tag"), match.QueryAll("tag")),
            format => format.QueryParam("tag", route => route.Tags)));

        var result = table.Match(new Uri("/search?tag=blue&TAG=green", UriKind.Relative));
        var route = Assert.IsType<SearchRoute>(result.Route);

        Assert.Equal("green", route.LastTag);
        Assert.Equal(new[] { "blue", "green" }, route.Tags);
        var tags = Assert.IsAssignableFrom<ICollection<string>>(route.Tags);
        Assert.Throws<NotSupportedException>(() => tags.Add("red"));
        Assert.Equal("/search?tag=blue&tag=green", table.Format(route));
    }

    [Fact]
    public void ConventionRouteMapsPathOnlyRecordRoute()
    {
        var table = RouteTable.Create(routes => routes.MapRoute<TestRoutes.StoreRoute>("/stores/{storeId}"));

        var result = table.Match(new Uri("/stores/northwind", UriKind.Relative));

        Assert.Equal(new TestRoutes.StoreRoute("northwind"), result.Route);
        Assert.Equal("/stores/northwind", table.Format(new TestRoutes.StoreRoute("northwind")));
    }

    [Fact]
    public void FormatPropagatesConventionPathGetterException()
    {
        var table = RouteTable.Create(routes => routes.MapRoute<ThrowingGetterRoute>("/names/{name}"));
        var failure = new InvalidOperationException("The route name could not be read.");
        var route = new ThrowingGetterRoute("sample") { GetterException = failure };

        Assert.Same(failure, Assert.Throws<InvalidOperationException>(() => table.Format(route)));
    }

    [Fact]
    public void FormatPropagatesConventionQueryGetterException()
    {
        var table = RouteTable.Create(routes => routes.MapRoute<ThrowingGetterRoute>(
            "/names", values => values.Query(route => route.Name)));
        var failure = new InvalidOperationException("The route name could not be read.");
        var route = new ThrowingGetterRoute("sample") { GetterException = failure };

        Assert.Same(failure, Assert.Throws<InvalidOperationException>(() => table.Format(route)));
    }

    [Fact]
    public void MatchReturnsInvalidValueWhenConventionConstructorRejectsInput()
    {
        var table = RouteTable.Create(routes => routes.MapRoute<ValidatedNameRoute>("/names/{name}"));

        var result = table.Match(new Uri("/names/invalid", UriKind.Relative));

        Assert.False(result.IsSuccess);
        var diagnostic = Assert.Single(result.Diagnostics);
        Assert.Equal("route.value.invalid", diagnostic.Code);
        Assert.Equal("The route name is invalid.", diagnostic.Message);
        Assert.Equal("/names/{name}", diagnostic.Data["template"]);
        Assert.Equal(typeof(ValidatedNameRoute).FullName, diagnostic.Data["routeType"]);
    }

    [Fact]
    public void MatchPropagatesUnexpectedConventionConstructorException()
    {
        var table = RouteTable.Create(routes => routes.MapRoute<ValidatedNameRoute>("/names/{name}"));

        Assert.Throws<ArgumentOutOfRangeException>(() =>
            table.Match(new Uri("/names/fault", UriKind.Relative)));
    }

    [Fact]
    public void ConventionRouteMapsMultiPathRecordRoute()
    {
        var table = RouteTable.Create(routes => routes.MapRoute<ConventionProductRoute>(
            "/stores/{storeId}/products/{productId:int}"));

        var result = table.Match(new Uri("/stores/northwind/products/123", UriKind.Relative));

        Assert.Equal(new ConventionProductRoute("northwind", 123), result.Route);
        Assert.Equal("/stores/northwind/products/123", table.Format(new ConventionProductRoute("northwind", 123)));
    }

    [Fact]
    public void ConventionRouteMapsOptionalQueryRoute()
    {
        var table = RouteTable.Create(routes => routes.MapRoute<ConventionProductRoute>(
            "/stores/{storeId}/products/{productId:int}",
            route => route.Query(product => product.Variant, "variant")));

        var withQuery = table.Match(new Uri("/stores/northwind/products/123?variant=blue", UriKind.Relative));
        var withoutQuery = table.Match(new Uri("/stores/northwind/products/123", UriKind.Relative));

        Assert.Equal(new ConventionProductRoute("northwind", 123, "blue"), withQuery.Route);
        Assert.Equal(new ConventionProductRoute("northwind", 123, null), withoutQuery.Route);
        Assert.Equal(
            "/stores/northwind/products/123?variant=blue",
            table.Format(new ConventionProductRoute("northwind", 123, "blue")));
        Assert.Equal(
            "/stores/northwind/products/123",
            table.Format(new ConventionProductRoute("northwind", 123, null)));
    }

    [Fact]
    public void ConventionRouteMapsDefaultedQueryRoute()
    {
        var table = RouteTable.Create(routes => routes.MapRoute<ConventionDefaultedQueryRoute>(
            "/stores/{storeId}",
            route => route.Query(value => value.Page)));

        var withQuery = table.Match(new Uri("/stores/northwind?page=7", UriKind.Relative));
        var withoutQuery = table.Match(new Uri("/stores/northwind", UriKind.Relative));

        Assert.Equal(new ConventionDefaultedQueryRoute("northwind", 7), withQuery.Route);
        Assert.Equal(new ConventionDefaultedQueryRoute("northwind"), withoutQuery.Route);
        Assert.Equal(
            "/stores/northwind?page=7",
            table.Format(new ConventionDefaultedQueryRoute("northwind", 7)));
        Assert.Equal(
            "/stores/northwind?page=1",
            table.Format(new ConventionDefaultedQueryRoute("northwind")));
    }

    [Fact]
    public void ConventionRouteMapsAndFormatsEverySupportedRepeatedQueryCollection()
    {
        var table = RouteTable.Create(routes => routes.MapRoute<ConventionCollectionQueryRoute>(
            "/collections",
            route => route
                .Query(value => value.ArrayValues, "array")
                .Query(value => value.EnumerableValues, "enumerable")
                .Query(value => value.ReadOnlyCollectionValues, "readOnlyCollection")
                .Query(value => value.ReadOnlyListValues, "readOnlyList")
                .Query(value => value.CollectionValues, "collection")
                .Query(value => value.ListInterfaceValues, "listInterface")
                .Query(value => value.ListValues, "list")));
        var uri = new Uri(
            "/collections?array=1&array=2&enumerable=3&enumerable=4" +
            "&readOnlyCollection=5&readOnlyCollection=6&readOnlyList=7&readOnlyList=8" +
            "&collection=9&collection=10&listInterface=11&listInterface=12&list=13&list=14",
            UriKind.Relative);

        var route = Assert.IsType<ConventionCollectionQueryRoute>(table.Match(uri).Route);

        Assert.Equal([1, 2], Assert.IsType<int[]>(route.ArrayValues));
        Assert.Equal([3, 4], route.EnumerableValues);
        Assert.Equal([5, 6], route.ReadOnlyCollectionValues);
        Assert.Equal([7, 8], route.ReadOnlyListValues);
        Assert.Equal([9, 10], route.CollectionValues);
        Assert.Equal([11, 12], route.ListInterfaceValues);
        Assert.Equal([13, 14], route.ListValues);
        Assert.IsType<int[]>(route.ReadOnlyListValues);
        Assert.IsType<List<int>>(route.ListValues);
        Assert.Equal(uri.OriginalString, table.Format(route));
    }

    [Fact]
    public void ConventionRepeatedQueryUsesElementCodec()
    {
        var table = RouteTable.Create(routes => routes
            .AddValueCodec<SlugValue>(static value => new SlugValue(value), static value => value.Value)
            .MapRoute<ConventionCustomCollectionRoute>(
                "/collections/custom",
                route => route.Query(value => value.Values, "value")));

        var route = Assert.IsType<ConventionCustomCollectionRoute>(table.Match(
            new Uri("/collections/custom?value=one&value=two", UriKind.Relative)).Route);

        Assert.Equal([new SlugValue("one"), new SlugValue("two")], route.Values);
        Assert.Equal("/collections/custom?value=one&value=two", table.Format(route));
    }

    [Fact]
    public void ConventionRepeatedQueryRejectsNullableValueTypeElements()
    {
        var exception = Assert.Throws<InvalidOperationException>(() => RouteTable.Create(routes =>
            routes.MapRoute<ConventionNullableCollectionRoute>(
                "/collections/nullable",
                route => route.Query(value => value.Values, "value"))));

        Assert.Contains("nullable value-type element", exception.Message);
    }

    [Fact]
    public void ConventionRepeatedQueryRejectsNestedCollections()
    {
        var exception = Assert.Throws<InvalidOperationException>(() => RouteTable.Create(routes =>
            routes.MapRoute<ConventionNestedCollectionRoute>(
                "/collections/nested",
                route => route.Query(value => value.Values, "value"))));

        Assert.Contains("nested collection element", exception.Message);
    }

    [Fact]
    public void ConventionRepeatedQueryRejectsUnsupportedCollectionShapes()
    {
        var matrixException = Assert.Throws<InvalidOperationException>(() => RouteTable.Create(routes =>
            routes.MapRoute<ConventionMatrixCollectionRoute>(
                "/collections/matrix",
                route => route.Query(value => value.Values, "value"))));
        var setException = Assert.Throws<InvalidOperationException>(() => RouteTable.Create(routes =>
            routes.MapRoute<ConventionSetCollectionRoute>(
                "/collections/set",
                route => route.Query(value => value.Values, "value"))));
        var legacyException = Assert.Throws<InvalidOperationException>(() => RouteTable.Create(routes =>
            routes.MapRoute<ConventionLegacyCollectionRoute>(
                "/collections/legacy",
                route => route.Query(value => value.Values, "value"))));

        Assert.Contains("unsupported query collection type", matrixException.Message);
        Assert.Contains("unsupported query collection type", setException.Message);
        Assert.Contains("unsupported query collection type", legacyException.Message);
    }

    [Fact]
    public void ConventionRouteInfersCamelCaseQueryNames()
    {
        var table = RouteTable.Create(routes => routes.MapRoute<ConventionQueryRoute>(
            "/stores/{storeId}",
            route => route
                .Query(value => value.MissionId)
                .Query(value => value.CoverImageDraftId)));

        var result = table.Match(new Uri("/stores/northwind?missionId=mission-123&coverImageDraftId=draft-456", UriKind.Relative));

        Assert.Equal(
            new ConventionQueryRoute("northwind", "mission-123", "draft-456"),
            result.Route);
        Assert.Equal(
            "/stores/northwind?missionId=mission-123&coverImageDraftId=draft-456",
            table.Format(new ConventionQueryRoute("northwind", "mission-123", "draft-456")));
    }

    [Fact]
    public void ConventionRouteInfersAcronymQueryNamesUsingJsonCamelCase()
    {
        var table = RouteTable.Create(routes => routes.MapRoute<ConventionAcronymQueryRoute>(
            "/values/{value}",
            route => route.Query(value => value.QRValue)));

        var result = table.Match(new Uri("/values/one?qrValue=abc", UriKind.Relative));

        Assert.Equal(new ConventionAcronymQueryRoute("one", "abc"), result.Route);
        Assert.Equal(
            "/values/one?qrValue=abc",
            table.Format(new ConventionAcronymQueryRoute("one", "abc")));
    }

    [Fact]
    public void ConventionRouteMapsMetadataQueryValues()
    {
        var table = RouteTable.Create(routes => routes.MapRoute<TestRoutes.StoreRoute>(
            "/stores/{storeId}",
            route => route
                .QueryMetadata(MissionIdMetadata)
                .QueryMetadata(RankMetadata)));

        var result = table.Match(new Uri("/stores/northwind?missionId=mission-1&rank=42", UriKind.Relative));

        Assert.Equal(new TestRoutes.StoreRoute("northwind"), result.Route);
        Assert.Equal("mission-1", result.Metadata[MissionIdMetadata.Name]);
        Assert.Equal(42, result.Metadata[RankMetadata.Name]);
        Assert.Equal(
            "/stores/northwind?missionId=mission-1&rank=42",
            table.Format(
                new TestRoutes.StoreRoute("northwind"),
                new Dictionary<string, object?>
                {
                    [MissionIdMetadata.Name] = "mission-1",
                    [RankMetadata.Name] = 42
                }));
    }

    [Fact]
    public void FormatAppRouteRequestHonorsRequestMetadata()
    {
        var table = RouteTable.Create(routes => routes.MapRoute<TestRoutes.StoreRoute>(
            "/stores/{storeId}",
            route => route.QueryMetadata(MissionIdMetadata)));
        var request = AppRouteRequest
            .For(new TestRoutes.StoreRoute("northwind"))
            .WithMetadata(MissionIdMetadata, "mission-1");

        Assert.Equal("/stores/northwind?missionId=mission-1", table.Format(request));
    }

    [Fact]
    public void FormatUriAppRouteRequestHonorsRequestMetadata()
    {
        var table = RouteTable.Create(routes => routes.MapRoute<TestRoutes.StoreRoute>(
            "/stores/{storeId}",
            route => route.QueryMetadata(MissionIdMetadata)));
        var request = AppRouteRequest
            .For(new TestRoutes.StoreRoute("northwind"))
            .WithMetadata(MissionIdMetadata, "mission-1");

        Assert.Equal(
            "https://example.com/stores/northwind?missionId=mission-1",
            table.FormatUri(request, new Uri("https://example.com")).ToString());
    }

    [Fact]
    public void FormatUriKeepsEscapedLiteralWithinBaseAuthority()
    {
        var table = RouteTable.Create(routes => routes.Map(
            "/%2Fevil.example",
            _ => new DocsIndexRoute()));

        Uri formatted = table.FormatUri(
            new DocsIndexRoute(),
            new Uri("https://trusted.example/app/"));

        Assert.Equal("trusted.example", formatted.Host);
        Assert.Equal("/%2Fevil.example", formatted.AbsolutePath);
        Assert.IsType<DocsIndexRoute>(table.Match(formatted).Route);
    }

    [Fact]
    public void AppRouteRequestRoundTripsSampleStyleMetadataQuery()
    {
        var table = RouteTable.Create(routes => routes.Map(
            "/stores/{storeId}/products/{productId:int}",
            match =>
            {
                match.QueryMetadata(CampaignMetadata);
                return new TestRoutes.ProductDetailRoute(
                    match.Path("storeId"),
                    match.Path<int>("productId"),
                    match.Query("variant"),
                    match.Query("promo"));
            },
            format => format
                .PathParam("storeId", route => route.StoreId)
                .PathParam("productId", route => route.ProductId)
                .QueryParam("variant", route => route.Variant)
                .QueryParam("promo", route => route.Promo)
                .QueryMetadata(CampaignMetadata)));
        var request = AppRouteRequest
            .For(new TestRoutes.ProductDetailRoute("northwind", 123, "blue", "spring"))
            .WithMetadata(CampaignMetadata, "spring-launch");

        var formatted = table.Format(request);
        var matched = table.Match(new Uri(formatted, UriKind.Relative));

        Assert.Equal(
            "/stores/northwind/products/123?variant=blue&promo=spring&campaign=spring-launch",
            formatted);
        Assert.Equal(request.Route, matched.Route);
        Assert.Equal("spring-launch", matched.Metadata[CampaignMetadata.Name]);
    }

    [Fact]
    public void ConventionRouteOmitsNullMetadataQueryValues()
    {
        var table = RouteTable.Create(routes => routes.MapRoute<TestRoutes.StoreRoute>(
            "/stores/{storeId}",
            route => route.QueryMetadata(MissionIdMetadata)));

        var result = table.Match(new Uri("/stores/northwind", UriKind.Relative));

        Assert.Empty(result.Metadata);
        Assert.Equal(
            "/stores/northwind",
            table.Format(
                new TestRoutes.StoreRoute("northwind"),
                new Dictionary<string, object?> { [MissionIdMetadata.Name] = null }));
    }

    [Fact]
    public void ExplicitRouteMapsMetadataQueryValues()
    {
        var table = RouteTable.Create(routes => routes.Map(
            "/stores/{storeId}",
            match =>
            {
                match.QueryMetadata(MissionIdMetadata);
                return new TestRoutes.StoreRoute(match.Path("storeId"));
            },
            format => format
                .PathParam("storeId", route => route.StoreId)
                .QueryMetadata(MissionIdMetadata)));

        var result = table.Match(new Uri("/stores/northwind?missionId=mission-1", UriKind.Relative));

        Assert.Equal(new TestRoutes.StoreRoute("northwind"), result.Route);
        Assert.Equal("mission-1", result.Metadata[MissionIdMetadata.Name]);
        Assert.Equal(
            "/stores/northwind?missionId=mission-1",
            table.Format(
                new TestRoutes.StoreRoute("northwind"),
                new Dictionary<string, object?> { [MissionIdMetadata.Name] = "mission-1" }));
    }

    [Fact]
    public void ConventionRouteExplicitQueryNameOverridesInferredName()
    {
        var table = RouteTable.Create(routes => routes.MapRoute<ConventionProductRoute>(
            "/stores/{storeId}/products/{productId:int}",
            route => route.Query(product => product.Variant, "sku")));

        var result = table.Match(new Uri("/stores/northwind/products/123?sku=blue", UriKind.Relative));

        Assert.Equal(new ConventionProductRoute("northwind", 123, "blue"), result.Route);
        Assert.Equal(
            "/stores/northwind/products/123?sku=blue",
            table.Format(new ConventionProductRoute("northwind", 123, "blue")));
    }

    [Fact]
    public void ConventionRouteRejectsDuplicateInferredQueryNameAtRegistration()
    {
        Assert.Throws<InvalidOperationException>(() => RouteTable.Create(routes =>
            routes.MapRoute<ConventionQueryRoute>(
                "/stores/{storeId}",
                route => route
                    .Query(value => value.CoverImageDraftId, "missionId")
                    .Query(value => value.MissionId))));
    }

    [Fact]
    public void ConventionRoutePreservesConstrainedPathBehavior()
    {
        var table = RouteTable.Create(routes => routes.MapRoute<OptionalProductRoute>("/products/{productId:int}"));

        Assert.Equal(new OptionalProductRoute(123), table.Match(new Uri("/products/123", UriKind.Relative)).Route);
        Assert.False(table.Match(new Uri("/products/not-a-number", UriKind.Relative)).IsSuccess);
        Assert.Equal("/products/123", table.Format(new OptionalProductRoute(123)));
    }

    [Fact]
    public void ConventionRouteUsesExplicitCustomValueCodecForMatchingAndFormatting()
    {
        var table = RouteTable.Create(routes => routes
            .AddValueCodec<SlugValue>(
                static value => new SlugValue(value.ToUpperInvariant()),
                static value => value.Value.ToLowerInvariant())
            .MapRoute<CustomSlugRoute>("/slugs/{slug}"));

        var match = table.Match(new Uri("/slugs/northwind", UriKind.Relative));

        Assert.Equal(new CustomSlugRoute(new SlugValue("NORTHWIND")), match.Route);
        Assert.Equal("/slugs/northwind", table.Format(match.Route!));
    }

    [Fact]
    public void ConventionRouteFormatsEveryValueShapeWithItsDeclaredCodecType()
    {
        var metadataKey = new RouteMetadataKey<IDeclaredRouteValue>("context");
        var table = RouteTable.Create(routes => routes
            .AddValueCodec<IDeclaredRouteValue>(
                static value => new DeclaredRouteValue(value.ToUpperInvariant()),
                static value => value.Value.ToLowerInvariant())
            .MapRoute<ConventionDeclaredCodecRoute>(
                "/declared/{id}",
                route => route
                    .Query(value => value.Filter, "filter")
                    .Query(value => value.Tags, "tag")
                    .QueryMetadata(metadataKey)));

        RouteMatchResult match = table.Match(new Uri(
            "/declared/ONE?filter=TWO&tag=THREE&tag=FOUR&context=FIVE",
            UriKind.Relative));

        var route = Assert.IsType<ConventionDeclaredCodecRoute>(match.Route);
        Assert.Equal("ONE", route.Id.Value);
        Assert.Equal("TWO", route.Filter!.Value);
        Assert.Equal(["THREE", "FOUR"], route.Tags!.Select(static value => value.Value));
        Assert.Equal(
            "FIVE",
            Assert.IsAssignableFrom<IDeclaredRouteValue>(match.Metadata[metadataKey.Name]).Value);
        Assert.Equal(
            "/declared/one?filter=two&tag=three&tag=four&context=five",
            table.Format(
                route,
                new Dictionary<string, object?>
                {
                    [metadataKey.Name] = new DeclaredRouteValue("FIVE")
                }));

        RouteMatchResult withoutOptionalValues = table.Match(new Uri("/declared/ONE", UriKind.Relative));
        Assert.Equal("/declared/one", table.Format(withoutOptionalValues.Route!));
    }

    [Theory]
    [InlineData(true, "/search?tag%20%26=a%2Bb%20%26&tag%20%26=&tag%20%26=%E9%9B%AA%2F%23&context%23=x%3Dy%25")]
    [InlineData(false, "/search?tag%20%26=a%2Bb%20%26&tag%20%26=&tag%20%26=&tag%20%26=%E9%9B%AA%2F%23&filter%3D=&context%23=x%3Dy%25&missing%3F=")]
    public void ConventionAndDelegateRoutesFormatTheSameQuery(bool omitWhenNull, string expected)
    {
        var context = new RouteMetadataKey<string>("context#");
        var missing = new RouteMetadataKey<string>("missing?");
        var convention = RouteTable.Create(routes => routes.MapRoute<QueryFormattingRoute>(
            "/search",
            format => format
                .Query(route => route.Tags, "tag &", omitWhenNull)
                .Query(route => route.Filter, "filter=", omitWhenNull)
                .QueryMetadata(context, omitWhenNull)
                .QueryMetadata(missing, omitWhenNull)));
        var delegates = RouteTable.Create(routes => routes.Map<QueryFormattingRoute>(
            "/search",
            match => new QueryFormattingRoute(match.QueryAll<string>("tag &"), match.Query<string>("filter=")),
            format => format
                .QueryParam<IReadOnlyList<string?>?>("tag &", route => route.Tags, omitWhenNull)
                .QueryParam<string?>("filter=", route => route.Filter, omitWhenNull)
                .QueryMetadata(context, omitWhenNull)
                .QueryMetadata(missing, omitWhenNull)));

        var route = new QueryFormattingRoute(["a+b &", null, "", "雪/#"], null);
        var metadata = new Dictionary<string, object?> { [context.Name] = "x=y%" };

        Assert.Equal(expected, convention.Format(route, metadata));
        Assert.Equal(expected, delegates.Format(route, metadata));
    }

    [Fact]
    public void FormatRejectsMetadataValuesWithAnIncompatibleType()
    {
        var key = new RouteMetadataKey<long>("cartId");
        var table = RouteTable.Create(routes => routes.MapRoute<CartRoute>(
            "/cart",
            route => route.QueryMetadata(key)));
        var route = new CartRoute();
        var metadata = new Dictionary<string, object?> { [key.Name] = 42 };

        FormatException error = Assert.Throws<FormatException>(
            () => table.Format(new AppRouteRequest(route, metadata)));

        Assert.Contains("cartId", error.Message, StringComparison.Ordinal);
        Assert.Contains("System.Int64", error.Message, StringComparison.Ordinal);
        Assert.Contains("System.Int32", error.Message, StringComparison.Ordinal);

        metadata[key.Name] = 42L;
        Assert.Equal("/cart?cartId=42", table.Format(new AppRouteRequest(route, metadata)));
    }

    [Fact]
    public void ExplicitRouteFormattersRetainDeclaredBaseTypesAndNullEmission()
    {
        var metadataKey = new RouteMetadataKey<DeclaredRouteValueBase>("context");
        var table = RouteTable.Create(routes => routes
            .AddValueCodec<DeclaredRouteValueBase>(
                static value => new ConcreteDeclaredRouteValue(value.ToUpperInvariant()),
                static value => value.Value.ToLowerInvariant())
            .Map<ExplicitDeclaredCodecRoute>(
                "/explicit/{id}",
                match =>
                {
                    match.QueryMetadata(metadataKey, omitWhenNull: false);
                    return new ExplicitDeclaredCodecRoute(
                        match.Path<DeclaredRouteValueBase>("id"),
                        match.Query<DeclaredRouteValueBase>("filter"),
                        match.QueryAll<DeclaredRouteValueBase>("tag"));
                },
                format => format
                    .PathParam<DeclaredRouteValueBase>("id", route => route.Id)
                    .QueryParam<DeclaredRouteValueBase?>(
                        "filter",
                        route => route.Filter,
                        omitWhenNull: false)
                    .QueryParam<IReadOnlyList<DeclaredRouteValueBase>?>(
                        "tag",
                        route => route.Tags,
                        omitWhenNull: false)
                    .QueryMetadata(metadataKey, omitWhenNull: false)));

        RouteMatchResult match = table.Match(new Uri(
            "/explicit/ONE?filter=TWO&tag=THREE&tag=FOUR&context=FIVE",
            UriKind.Relative));

        var route = Assert.IsType<ExplicitDeclaredCodecRoute>(match.Route);
        Assert.Equal("ONE", route.Id.Value);
        Assert.Equal("TWO", route.Filter!.Value);
        Assert.Equal(["THREE", "FOUR"], route.Tags!.Select(static value => value.Value));
        Assert.Equal(
            "FIVE",
            Assert.IsAssignableFrom<DeclaredRouteValueBase>(match.Metadata[metadataKey.Name]).Value);
        Assert.Equal(
            "/explicit/one?filter=two&tag=three&tag=four&context=five",
            table.Format(
                route,
                new Dictionary<string, object?>
                {
                    [metadataKey.Name] = new ConcreteDeclaredRouteValue("FIVE")
                }));
        Assert.Equal(
            "/explicit/one?filter=&tag=&context=",
            table.Format(new ExplicitDeclaredCodecRoute(new ConcreteDeclaredRouteValue("ONE"))));
    }

    [Fact]
    public void ExplicitTypedScalarFormattersUseExactRuntimeCodecWhenDeclaredCodecIsMissing()
    {
        var table = RouteTable.Create(routes => routes
            .AddValueCodec<DeclaredRouteValue>(
                static value => new DeclaredRouteValue(value),
                static value => $"interface-{value.Value.ToLowerInvariant()}")
            .AddValueCodec<ConcreteDeclaredRouteValue>(
                static value => new ConcreteDeclaredRouteValue(value),
                static value => $"base-{value.Value.ToLowerInvariant()}")
            .Map<ExplicitRuntimeScalarCodecRoute>(
                "/runtime/{id}",
                match => new ExplicitRuntimeScalarCodecRoute(
                    new DeclaredRouteValue(match.Path("id")),
                    match.Query("filter") is { } filter
                        ? new ConcreteDeclaredRouteValue(filter)
                        : null),
                format => format
                    .PathParam<IDeclaredRouteValue>("id", route => route.Id)
                    .QueryParam<DeclaredRouteValueBase?>("filter", route => route.Filter)));

        Assert.Equal(
            "/runtime/interface-one?filter=base-two",
            table.Format(new ExplicitRuntimeScalarCodecRoute(
                new DeclaredRouteValue("ONE"),
                new ConcreteDeclaredRouteValue("TWO"))));
    }

    [Fact]
    public void ExplicitTypedCollectionsUseExactRuntimeCodecsAndPreserveNulls()
    {
        var table = RouteTable.Create(routes => routes
            .AddValueCodec<DeclaredRouteValue>(
                static value => new DeclaredRouteValue(value),
                static value => $"runtime-{value.Value.ToLowerInvariant()}")
            .Map<ExplicitRuntimeCollectionCodecRoute>(
                "/runtime-collections",
                _ => new ExplicitRuntimeCollectionCodecRoute(),
                format => format
                    .QueryParam<List<object?>?>(
                        "object",
                        route => route.ObjectValues,
                        omitWhenNull: false)
                    .QueryParam<IReadOnlyList<IDeclaredRouteValue?>?>(
                        "interface",
                        route => route.InterfaceValues,
                        omitWhenNull: false)));

        Assert.Equal(
            "/runtime-collections?object=one&object=2&object=&object=runtime-three" +
            "&interface=runtime-four&interface=",
            table.Format(new ExplicitRuntimeCollectionCodecRoute(
                ["one", 2, null, new DeclaredRouteValue("THREE")],
                [new DeclaredRouteValue("FOUR"), null])));
        Assert.Equal(
            "/runtime-collections?object=&interface=",
            table.Format(new ExplicitRuntimeCollectionCodecRoute()));
    }

    [Fact]
    public void ExplicitTypedFormatterFormatsCollectionsThatConventionBindingRejects()
    {
        var route = new ExplicitCollectionShapeRoute(
            new[,] { { 1, 2 }, { 3, 4 } },
            ["tag"],
            [5, null, 6],
            [["one", "two"]]);
        var table = RouteTable.Create(routes => routes
            .AddValueCodec<string[]>(static value => value.Split('-'), static value => string.Join("-", value))
            .Map<ExplicitCollectionShapeRoute>(
                "/collections",
                _ => route,
                format => format
                    .QueryParam<int[,]>("matrix", value => value.Matrix)
                    .QueryParam<HashSet<string>>("set", value => value.Set)
                    .QueryParam<IReadOnlyList<int?>>("nullable", value => value.Nullable, omitWhenNull: false)
                    .QueryParam<IReadOnlyList<string[]>>("nested", value => value.Nested)));

        Assert.Equal(
            "/collections?matrix=1&matrix=2&matrix=3&matrix=4&set=tag&nullable=5&nullable=&nullable=6&nested=one-two",
            table.Format(route));
    }

    [Fact]
    public void ExplicitTypedFormatterReportsMissingExactRuntimeCodec()
    {
        var table = RouteTable.Create(routes => routes
            .Map<ExplicitDeclaredCodecPrecedenceRoute>(
                "/missing/{id}",
                match => new ExplicitDeclaredCodecPrecedenceRoute(
                    new DeclaredRouteValue(match.Path("id"))),
                format => format.PathParam<IDeclaredRouteValue>("id", route => route.Id)));

        var exception = Assert.Throws<NotSupportedException>(() =>
            table.Format(new ExplicitDeclaredCodecPrecedenceRoute(new DeclaredRouteValue("ONE"))));

        Assert.Contains(typeof(DeclaredRouteValue).FullName!, exception.Message, StringComparison.Ordinal);
        Assert.DoesNotContain(typeof(IDeclaredRouteValue).FullName!, exception.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void ExplicitTypedFormattersPreferRegisteredDeclaredCodecs()
    {
        var table = RouteTable.Create(routes => routes
            .AddValueCodec<IDeclaredRouteValue>(
                static value => new DeclaredRouteValue(value),
                static value => $"declared-{value.Value.ToLowerInvariant()}")
            .AddValueCodec<DeclaredRouteValue>(
                static value => new DeclaredRouteValue(value),
                static value => $"runtime-{value.Value.ToLowerInvariant()}")
            .Map<ExplicitDeclaredCodecPrecedenceRoute>(
                "/precedence/{id}",
                match => new ExplicitDeclaredCodecPrecedenceRoute(
                    new DeclaredRouteValue(match.Path("id"))),
                format => format
                    .PathParam<IDeclaredRouteValue>("id", route => route.Id)
                    .QueryParam<IReadOnlyList<IDeclaredRouteValue?>?>(
                        "value",
                        route => route.Values,
                        omitWhenNull: false)));

        Assert.Equal(
            "/precedence/declared-one?value=declared-two&value=",
            table.Format(new ExplicitDeclaredCodecPrecedenceRoute(
                new DeclaredRouteValue("ONE"),
                [new DeclaredRouteValue("TWO"), null])));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void ExplicitTypedFormatterDoesNotFallBackAfterDeclaredCodecFailure(bool returnsNull)
    {
        var runtimeCodecCalls = 0;
        var table = RouteTable.Create(routes => routes
            .AddValueCodec<IDeclaredRouteValue>(
                static value => new DeclaredRouteValue(value),
                _ => returnsNull
                    ? null!
                    : throw new FormatException("Declared codec failure."))
            .AddValueCodec<DeclaredRouteValue>(
                static value => new DeclaredRouteValue(value),
                value =>
                {
                    runtimeCodecCalls++;
                    return value.Value;
                })
            .Map<ExplicitDeclaredCodecPrecedenceRoute>(
                "/failure/{id}",
                match => new ExplicitDeclaredCodecPrecedenceRoute(
                    new DeclaredRouteValue(match.Path("id"))),
                format => format.PathParam<IDeclaredRouteValue>("id", route => route.Id)));

        if (returnsNull)
            Assert.Throws<InvalidOperationException>(() =>
                table.Format(new ExplicitDeclaredCodecPrecedenceRoute(new DeclaredRouteValue("ONE"))));
        else
            Assert.Throws<FormatException>(() =>
                table.Format(new ExplicitDeclaredCodecPrecedenceRoute(new DeclaredRouteValue("ONE"))));
        Assert.Equal(0, runtimeCodecCalls);
    }

    [Fact]
    public void ConventionRouteRejectsMissingCustomValueCodecWhenTableIsBuilt()
    {
        var exception = Assert.Throws<InvalidOperationException>(() => RouteTable.Create(routes =>
            routes.MapRoute<CustomSlugRoute>("/slugs/{slug}")));

        Assert.Contains("requires a registered codec", exception.Message);
    }

    [Fact]
    public void ConventionRouteRejectsNonNullableOptionalPathParameterAtRegistration()
    {
        var exception = Assert.Throws<InvalidOperationException>(() => RouteTable.Create(routes =>
            routes.MapRoute<RequiredProductIdRoute>("/products/{productId:int?}")));

        Assert.Contains("path value may be absent", exception.Message);
        Assert.Contains("nullable or provide a default value", exception.Message);
    }

    [Fact]
    public void ConventionRouteRejectsMissingPathMemberAtRegistration()
    {
        Assert.Throws<InvalidOperationException>(() => RouteTable.Create(routes =>
            routes.MapRoute<MissingPathMemberRoute>("/values/{value}")));
    }

    [Fact]
    public void ConventionRouteRejectsRouteWithNoUsableConstructorAtRegistration()
    {
        Assert.Throws<InvalidOperationException>(() => RouteTable.Create(routes =>
            routes.MapRoute<NoUsableConstructorRoute>("/values/{value}")));
    }

    [Fact]
    public void ConventionRouteRejectsUnmarkedConstructorForRequiredPropertyAtRegistration()
    {
        var error = Assert.Throws<InvalidOperationException>(() => RouteTable.Create(routes =>
            routes.MapRoute<RequiredTitleRoute>("/routes/{id}")));

        Assert.Contains(nameof(RequiredTitleRoute), error.Message);
        Assert.Contains(nameof(SetsRequiredMembersAttribute), error.Message);
    }

    [Theory]
    [InlineData("/routes/{id}", "/routes/5")]
    [InlineData("/routes/{id}/{section}", "/routes/5/books")]
    public void ConventionRouteSelectsMarkedConstructorForInheritedRequiredField(string template, string path)
    {
        var table = RouteTable.Create(routes => routes.MapRoute<InheritedTitleRoute>(template));

        var route = Assert.IsType<InheritedTitleRoute>(table.Match(new Uri(path, UriKind.Relative)).Route);

        Assert.Equal(5, route.Id);
        Assert.Equal(route.Section ?? "Default", route.Title);
    }

    [Fact]
    public void ConventionRouteRejectsNonNullableReferenceTypeQueryConstructorParameterAtRegistration()
    {
        var exception = Assert.Throws<InvalidOperationException>(() => RouteTable.Create(routes =>
            routes.MapRoute<RequiredReferenceQueryRoute>(
                "/stores/{storeId}",
                route => route.Query(value => value.Variant, "variant"))));

        Assert.Contains("query values are always optional", exception.Message);
        Assert.Contains("nullable or provide a default value", exception.Message);
    }

    [Fact]
    public void ConventionRouteRejectsNonNullableValueTypeQueryConstructorParameterAtRegistration()
    {
        var exception = Assert.Throws<InvalidOperationException>(() => RouteTable.Create(routes =>
            routes.MapRoute<RequiredValueQueryRoute>(
                "/stores/{storeId}",
                route => route.Query(value => value.Page))));

        Assert.Contains("query values are always optional", exception.Message);
        Assert.Contains("nullable or provide a default value", exception.Message);
    }

    [Fact]
    public void ConventionRouteRejectsObliviousReferenceTypeQueryConstructorParameterAtRegistration()
    {
        var exception = Assert.Throws<InvalidOperationException>(() => RouteTable.Create(routes =>
            routes.MapRoute<ObliviousQueryRoute>(
                "/stores/{storeId}",
                route => route.Query(value => value.Variant, "variant"))));

        Assert.Contains("query values are always optional", exception.Message);
        Assert.Contains("nullable or provide a default value", exception.Message);
    }

    [Fact]
    public void ConventionRouteRejectsMismatchedQueryPropertyAndConstructorTypesAtRegistration()
    {
        var exception = Assert.Throws<InvalidOperationException>(() => RouteTable.Create(routes =>
            routes.MapRoute<MismatchedCollectionQueryRoute>(
                "/search",
                route => route.Query(value => value.Values, "value"))));

        Assert.Contains("types must match", exception.Message);
    }

    [Fact]
    public void ConventionRouteRejectsUnsupportedQueryExpressionAtRegistration()
    {
        Assert.Throws<InvalidOperationException>(() => RouteTable.Create(routes =>
            routes.MapRoute<ValueRoute>(
                "/values/{value}",
                route => route.Query(value => value.Value.Length, "length"))));
    }

    [Fact]
    public void LiteralRoutesWinOverGenericRoutesRegardlessOfRegistrationOrder()
    {
        var table = RouteTable.Create(routes => routes
            .Map(
                "/products/{productId:int}",
                match => new OptionalProductRoute(match.Path<int>("productId")),
                format => format.PathParam("productId", route => route.ProductId))
            .Map(
                "/products/new",
                _ => new NewProductRoute()));

        Assert.IsType<NewProductRoute>(table.Match(new Uri("/products/new", UriKind.Relative)).Route);
        Assert.Equal(new OptionalProductRoute(123), table.Match(new Uri("/products/123", UriKind.Relative)).Route);
    }

    [Fact]
    public void MatchDecodesLiteralSegmentsBeforeCandidateSelection()
    {
        var table = RouteTable.Create(routes => routes
            .Map(
                "/stores/northwind",
                _ => new TestRoutes.StoreRoute("northwind")));

        Assert.Equal(
            new TestRoutes.StoreRoute("northwind"),
            table.Match(new Uri("/stores/north%77ind", UriKind.Relative)).Route);
    }

    [Fact]
    public void MatchRetainsGenericCandidatesWhenLongerLiteralPrefixDoesNotMatch()
    {
        var table = RouteTable.Create(routes => routes
            .Map(
                "/products/new/details",
                _ => new NewProductRoute())
            .Map(
                "/products/{slug}",
                match => new ProductSlugRoute(match.Path("slug")),
                format => format.PathParam("slug", route => route.Slug)));

        Assert.Equal(new ProductSlugRoute("other"), table.Match(new Uri("/products/other", UriKind.Relative)).Route);
    }

    [Fact]
    public void ExactShorterRoutesWinOverOptionalTrailingRoutesRegardlessOfRegistrationOrder()
    {
        var table = RouteTable.Create(routes => routes
            .Map(
                "/stores/{storeId}/{section?}",
                match => new StoreSectionRoute(match.Path("storeId"), match.PathOptional("section")),
                format => format
                    .PathParam("storeId", route => route.StoreId)
                    .PathParam("section", route => route.Section))
            .Map(
                "/stores/{storeId}",
                match => new TestRoutes.StoreRoute(match.Path("storeId")),
                format => format.PathParam("storeId", route => route.StoreId)));

        Assert.Equal(new TestRoutes.StoreRoute("northwind"), table.Match(new Uri("/stores/northwind", UriKind.Relative)).Route);
        Assert.Equal(
            new StoreSectionRoute("northwind", "catalog"),
            table.Match(new Uri("/stores/northwind/catalog", UriKind.Relative)).Route);
    }

    [Fact]
    public void ExactShorterRoutesWinOverCatchAllRoutesRegardlessOfRegistrationOrder()
    {
        var table = RouteTable.Create(routes => routes
            .Map(
                "/docs/{*path}",
                match => new DocsRoute(match.Path("path")),
                format => format.PathParam("path", route => route.Path))
            .Map(
                "/docs",
                _ => new DocsIndexRoute()));

        Assert.IsType<DocsIndexRoute>(table.Match(new Uri("/docs", UriKind.Relative)).Route);
        Assert.Equal(new DocsRoute("guides/install"), table.Match(new Uri("/docs/guides/install", UriKind.Relative)).Route);
    }

    [Fact]
    public void RequiredParameterRoutesCanCoexistWithCatchAllRoutes()
    {
        var table = RouteTable.Create(routes => routes
            .Map(
                "/docs/{*path}",
                match => new DocsRoute(match.Path("path")),
                format => format.PathParam("path", route => route.Path))
            .Map(
                "/docs/{section}",
                match => new ValueRoute(match.Path("section")),
                format => format.PathParam("section", route => route.Value)));

        Assert.Equal(new ValueRoute("guide"), table.Match(new Uri("/docs/guide", UriKind.Relative)).Route);
        Assert.Equal(new DocsRoute("guides/install"), table.Match(new Uri("/docs/guides/install", UriKind.Relative)).Route);
    }

    [Fact]
    public void TemplatesWithDifferentLiteralCasingMatchDistinctRoutes()
    {
        var table = RouteTable.Create(routes => routes
            .MapRoute<TestRoutes.StoreRoute>("/Stores/{storeId}")
            .MapRoute<TestRoutes.CatalogRoute>("/stores/{storeId}"));

        Assert.Equal(new TestRoutes.StoreRoute("northwind"), table.Match(new Uri("/Stores/northwind", UriKind.Relative)).Route);
        Assert.Equal(new TestRoutes.CatalogRoute("northwind"), table.Match(new Uri("/stores/northwind", UriKind.Relative)).Route);

        RouteMatchResult unmatched = table.Match(new Uri("/STORES/northwind", UriKind.Relative));
        Assert.False(unmatched.IsSuccess);
        Assert.Equal("route.not_matched", Assert.Single(unmatched.Diagnostics).Code);
    }

    [Fact]
    public void DuplicateTemplatesAreRejected()
    {
        InvalidOperationException exception = Assert.Throws<InvalidOperationException>(() => RouteTable.Create(routes => routes
            .Map(
                "/stores/{storeId}",
                match => new TestRoutes.StoreRoute(match.Path("storeId")),
                format => format.PathParam("storeId", route => route.StoreId))
            .Map(
                "/stores/{storeId}",
                match => new TestRoutes.CatalogRoute(match.Path("storeId")),
                format => format.PathParam("storeId", route => route.StoreId))));

        Assert.Equal("Route template '/stores/{storeId}' is registered more than once.", exception.Message);
    }

    [Fact]
    public void MultipleFluentTemplatesForSameExactRouteTypeAreRejected()
    {
        InvalidOperationException exception = Assert.Throws<InvalidOperationException>(() => RouteTable.Create(routes => routes
            .Map(
                "/stores/{storeId}",
                match => new TestRoutes.StoreRoute(match.Path("storeId")),
                format => format.PathParam("storeId", route => route.StoreId))
            .Map(
                "/legacy-stores/{storeId}",
                match => new TestRoutes.StoreRoute(match.Path("storeId")),
                format => format.PathParam("storeId", route => route.StoreId))));

        Assert.Equal(
            $"Route type '{typeof(TestRoutes.StoreRoute).FullName}' is registered with multiple canonical templates: " +
            "'/legacy-stores/{storeId}', '/stores/{storeId}'. Register one template per exact route type and normalize " +
            "aliases with INavigationRequestTransformer.",
            exception.Message);
    }

    [Fact]
    public void FluentAndConventionTemplatesForSameExactRouteTypeAreRejected()
    {
        InvalidOperationException exception = Assert.Throws<InvalidOperationException>(() => RouteTable.Create(routes => routes
            .Map(
                "/aliases/{value}",
                match => new ValueRoute(match.Path("value")),
                format => format.PathParam("value", route => route.Value))
            .MapRoute<ValueRoute>("/values/{value}")));

        Assert.Contains($"Route type '{typeof(ValueRoute).FullName}'", exception.Message, StringComparison.Ordinal);
        Assert.Contains("'/aliases/{value}', '/values/{value}'", exception.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void ModuleCompositionRejectsMultipleTemplatesForSameExactRouteType()
    {
        InvalidOperationException exception = Assert.Throws<InvalidOperationException>(() => RouteTable.Create(routes => routes
            .AddModule(new ModuleRoutes())
            .MapRoute<ModuleRoute>("/legacy-modules/{value}")));

        Assert.Contains($"Route type '{typeof(ModuleRoute).FullName}'", exception.Message, StringComparison.Ordinal);
        Assert.Contains("'/legacy-modules/{value}', '/modules/{value}'", exception.Message, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void DuplicateRouteTypeMessageIsIndependentOfRegistrationOrder(bool reverse)
    {
        InvalidOperationException exception = Assert.Throws<InvalidOperationException>(() => RouteTable.Create(routes =>
        {
            if (reverse)
            {
                routes.MapRoute<ValueRoute>("/z/{value}");
                routes.MapRoute<ValueRoute>("/a/{value}");
            }
            else
            {
                routes.MapRoute<ValueRoute>("/a/{value}");
                routes.MapRoute<ValueRoute>("/z/{value}");
            }
        }));

        Assert.Contains("'/a/{value}', '/z/{value}'", exception.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void DistinctBaseAndDerivedRouteTypesMayUseDifferentTemplates()
    {
        RouteTable table = RouteTable.Create(routes => routes
            .Map("/base", _ => new BasePolymorphicRoute())
            .Map("/derived", _ => new DerivedPolymorphicRoute()));

        Assert.IsType<BasePolymorphicRoute>(table.Match(new Uri("/base", UriKind.Relative)).Route);
        Assert.IsType<DerivedPolymorphicRoute>(table.Match(new Uri("/derived", UriKind.Relative)).Route);
    }

    [Fact]
    public void MissingPathFormattersAreRejectedAtRegistration()
    {
        Assert.Throws<InvalidOperationException>(() => RouteTable.Create(routes => routes
            .Map(
                "/stores/{storeId}",
                match => new TestRoutes.StoreRoute(match.Path("storeId")))));
    }

    [Fact]
    public void AmbiguousOverlappingTemplatesAreRejected()
    {
        Assert.Throws<InvalidOperationException>(() => RouteTable.Create(routes => routes
            .Map(
                "/products/{id}",
                match => new DocsRoute(match.Path("id")),
                format => format.PathParam("id", route => route.Path))
            .Map(
                "/products/{slug}",
                match => new DocsRoute(match.Path("slug")),
                format => format.PathParam("slug", route => route.Path))));
    }

    [Theory]
    [InlineData("int", "INT")]
    [InlineData("int", "long")]
    [InlineData("long", "int")]
    [InlineData("int", "decimal")]
    [InlineData("decimal", "int")]
    [InlineData("long", "decimal")]
    [InlineData("decimal", "long")]
    [InlineData("bool", "alpha")]
    [InlineData("alpha", "bool")]
    [InlineData("alpha", "guid")]
    [InlineData("guid", "alpha")]
    [InlineData("int", "guid")]
    [InlineData("guid", "int")]
    [InlineData("long", "guid")]
    [InlineData("guid", "long")]
    [InlineData("decimal", "guid")]
    [InlineData("guid", "decimal")]
    public void OverlappingConstrainedTemplatesAreRejected(string leftConstraint, string rightConstraint)
    {
        InvalidOperationException exception = Assert.Throws<InvalidOperationException>(() => RouteTable.Create(routes => routes
            .Map(
                $"/values/{{value:{leftConstraint}}}",
                match => new LeftConstrainedRoute(match.Path("value")),
                format => format.PathParam("value", route => route.Value))
            .Map(
                $"/values/{{value:{rightConstraint}}}",
                match => new RightConstrainedRoute(match.Path("value")),
                format => format.PathParam("value", route => route.Value))));

        Assert.Equal(
            $"Route templates '/values/{{value:{leftConstraint}}}' and '/values/{{value:{rightConstraint}}}' are ambiguous.",
            exception.Message);
    }

    [Fact]
    public void OverlappingConstrainedRequiredAndOptionalTemplatesAreRejected()
    {
        Assert.Throws<InvalidOperationException>(() => RouteTable.Create(routes => routes
            .Map(
                "/{id:int}",
                match => new RequiredProductIdRoute(match.Path<int>("id")),
                format => format.PathParam("id", route => route.ProductId))
            .Map(
                "/{id:int?}",
                match => new OptionalProductRoute(match.PathOptional<int>("id")),
                format => format.PathParam("id", route => route.ProductId))));
    }

    [Theory]
    [InlineData("int", "alpha", "123", "northwind")]
    [InlineData("alpha", "int", "northwind", "123")]
    [InlineData("long", "alpha", "2147483648", "northwind")]
    [InlineData("alpha", "long", "northwind", "2147483648")]
    [InlineData("decimal", "alpha", "1.5", "northwind")]
    [InlineData("alpha", "decimal", "northwind", "1.5")]
    [InlineData("int", "bool", "123", "true")]
    [InlineData("bool", "int", "true", "123")]
    [InlineData("long", "bool", "2147483648", "true")]
    [InlineData("bool", "long", "true", "2147483648")]
    [InlineData("INT", "BoOl", "123", "true")]
    [InlineData("decimal", "bool", "1.5", "true")]
    [InlineData("bool", "decimal", "true", "1.5")]
    [InlineData("guid", "bool", "00000000-0000-0000-0000-000000000001", "true")]
    [InlineData("bool", "guid", "true", "00000000-0000-0000-0000-000000000001")]
    public void DisjointConstrainedTemplatesCanCoexist(
        string leftConstraint,
        string rightConstraint,
        string leftValue,
        string rightValue)
    {
        var table = RouteTable.Create(routes => routes
            .Map(
                $"/values/{{value:{leftConstraint}}}",
                match => new LeftConstrainedRoute(match.Path("value")),
                format => format.PathParam("value", route => route.Value))
            .Map(
                $"/values/{{value:{rightConstraint}}}",
                match => new RightConstrainedRoute(match.Path("value")),
                format => format.PathParam("value", route => route.Value)));

        Assert.Equal(
            new LeftConstrainedRoute(leftValue),
            table.Match(new Uri($"/values/{leftValue}", UriKind.Relative)).Route);
        Assert.Equal(
            new RightConstrainedRoute(rightValue),
            table.Match(new Uri($"/values/{rightValue}", UriKind.Relative)).Route);
    }

    [Fact]
    public void CustomConstraintMatchesValidValuesAndRejectsInvalidValues()
    {
        var table = RouteTable.Create(routes => routes
            .AddConstraint("slug", IsSlug)
            .Map(
                "/stores/{storeId:slug}",
                match => new SlugRoute(match.Path("storeId")),
                format => format.PathParam("storeId", route => route.Value)));

        Assert.Equal(new SlugRoute("northwind-1"), table.Match(new Uri("/stores/northwind-1", UriKind.Relative)).Route);
        Assert.False(table.Match(new Uri("/stores/Northwind", UriKind.Relative)).IsSuccess);
        Assert.Equal("/stores/northwind-1", table.Format(new SlugRoute("northwind-1")));
    }

    [Fact]
    public void CustomConstraintRejectsInvalidFormattedValues()
    {
        var table = RouteTable.Create(routes => routes
            .AddConstraint("slug", IsSlug)
            .Map(
                "/stores/{storeId:slug}",
                match => new SlugRoute(match.Path("storeId")),
                format => format.PathParam("storeId", route => route.Value)));

        Assert.Throws<InvalidOperationException>(() => table.Format(new SlugRoute("Northwind")));
    }

    [Fact]
    public void OptionalCustomConstrainedPathParamsCanBeOmittedOrPresent()
    {
        var table = RouteTable.Create(routes => routes
            .AddConstraint("culture", IsCultureCode)
            .Map(
                "/catalog/{culture:culture?}",
                match => new CultureRoute(match.PathOptional("culture")),
                format => format.PathParam("culture", route => route.Culture)));

        Assert.Equal(new CultureRoute(null), table.Match(new Uri("/catalog", UriKind.Relative)).Route);
        Assert.Equal(new CultureRoute("en-US"), table.Match(new Uri("/catalog/en-US", UriKind.Relative)).Route);
        Assert.False(table.Match(new Uri("/catalog/english", UriKind.Relative)).IsSuccess);
        Assert.Equal("/catalog", table.Format(new CultureRoute(null)));
        Assert.Equal("/catalog/en-US", table.Format(new CultureRoute("en-US")));
    }

    [Fact]
    public void CustomConstraintsAreBuilderScoped()
    {
        var table = RouteTable.Create(routes => routes
            .AddConstraint("slug", IsSlug)
            .Map(
                "/stores/{storeId:slug}",
                match => new SlugRoute(match.Path("storeId")),
                format => format.PathParam("storeId", route => route.Value)));

        Assert.Equal(new SlugRoute("northwind"), table.Match(new Uri("/stores/northwind", UriKind.Relative)).Route);
        Assert.Throws<ArgumentException>(() => RouteTemplate.Parse("/stores/{storeId:slug}"));
        Assert.Throws<ArgumentException>(() => RouteTable.Create(routes => routes.Map(
            "/stores/{storeId:slug}",
            match => new SlugRoute(match.Path("storeId")),
            format => format.PathParam("storeId", route => route.Value))));
    }

    [Fact]
    public void BuiltInConstraintsCannotBeRedefined()
    {
        Assert.Throws<ArgumentException>(() => RouteTable.Create(routes => routes.AddConstraint("int", _ => true)));
    }

    [Fact]
    public void OverlappingCustomConstraintsAreRejectedUnlessDeclaredDisjoint()
    {
        Assert.Throws<InvalidOperationException>(() => RouteTable.Create(routes => routes
            .AddConstraint("slug", IsSlug)
            .AddConstraint("sku", IsSku)
            .Map(
                "/values/{value:slug}",
                match => new LeftConstrainedRoute(match.Path("value")),
                format => format.PathParam("value", route => route.Value))
            .Map(
                "/values/{value:sku}",
                match => new RightConstrainedRoute(match.Path("value")),
                format => format.PathParam("value", route => route.Value))));

        var table = RouteTable.Create(routes => routes
            .AddConstraint("digits", value => value.Length > 0 && value.All(char.IsDigit), disjointWith: new[] { "letters" })
            .AddConstraint("letters", value => value.Length > 0 && value.All(char.IsLetter))
            .Map(
                "/values/{value:digits}",
                match => new LeftConstrainedRoute(match.Path("value")),
                format => format.PathParam("value", route => route.Value))
            .Map(
                "/values/{value:letters}",
                match => new RightConstrainedRoute(match.Path("value")),
                format => format.PathParam("value", route => route.Value)));

        Assert.Equal(new LeftConstrainedRoute("123"), table.Match(new Uri("/values/123", UriKind.Relative)).Route);
        Assert.Equal(new RightConstrainedRoute("northwind"), table.Match(new Uri("/values/northwind", UriKind.Relative)).Route);
    }

    [Fact]
    public void CustomConstraintsDeclaredDisjointFromBuiltInsCanCoexist()
    {
        var table = RouteTable.Create(routes => routes
            .AddConstraint("slug", value => value.Length > 0 && value.All(ch => char.IsLower(ch) || ch == '-'), disjointWith: new[] { "int" })
            .Map(
                "/values/{value:int}",
                match => new LeftConstrainedRoute(match.Path("value")),
                format => format.PathParam("value", route => route.Value))
            .Map(
                "/values/{value:slug}",
                match => new RightConstrainedRoute(match.Path("value")),
                format => format.PathParam("value", route => route.Value)));

        Assert.Equal(new LeftConstrainedRoute("123"), table.Match(new Uri("/values/123", UriKind.Relative)).Route);
        Assert.Equal(new RightConstrainedRoute("northwind"), table.Match(new Uri("/values/northwind", UriKind.Relative)).Route);
    }

    [Theory]
    [InlineData("/docs/{*path}/edit")]
    [InlineData("/catalog/{category?}/products")]
    [InlineData("/stores/{id:regex}")]
    [InlineData("/stores/{id}/{id}")]
    public void InvalidTemplatesAreRejected(string template)
    {
        Assert.ThrowsAny<Exception>(() => RouteTable.Create(routes => routes.Map(
            template,
            _ => new NewProductRoute(),
            format => format.PathParam("id", _ => "value").PathParam("path", _ => "value").PathParam("category", _ => "value"))));
    }

    [Theory]
    [InlineData("{*path:int}")]
    [InlineData("{*path?}")]
    [InlineData("{path??}")]
    [InlineData("{path?:int?}")]
    [InlineData("{pa?th}")]
    [InlineData("{**path}")]
    [InlineData("{a{b}")]
    [InlineData("{a}b}")]
    [InlineData("{a*b}")]
    [InlineData("{item id}")]
    [InlineData("{a.b}")]
    [InlineData("{*}")]
    [InlineData("{:int}")]
    public void RegistrationRejectsMalformedPathParameters(string segment)
    {
        var exception = Assert.Throws<ArgumentException>(() => RouteTable.Create(routes => routes.Map(
            $"/docs/{segment}", _ => new DocsIndexRoute())));

        Assert.Contains(segment, exception.Message);
    }

    [Theory]
    [InlineData("item-id")]
    [InlineData("商品_2")]
    [InlineData("Cafe\u0301")]
    [InlineData("\U00010400")]
    public void ExplicitMapSupportsCompatibleParameterNames(string name)
    {
        RouteTable table = RouteTable.Create(routes => routes.Map(
            $"/products/{{{name}}}",
            match => new ProductSlugRoute(match.Path(name)),
            format => format.PathParam(name, route => route.Slug)));

        var route = new ProductSlugRoute("example");
        Assert.Equal("/products/example", table.Format(route));
        Assert.Equal(route, table.Match(new Uri("/products/example", UriKind.Relative)).Route);
    }

    private sealed record CatalogCategoryRoute(string StoreId, string? Category) : AppRoute;

    private sealed record StoreSectionRoute(string StoreId, string? Section) : AppRoute;

    private sealed record OptionalProductRoute(int? ProductId) : AppRoute;

    private sealed record OptionalReportRoute(string? Year, string? Month) : AppRoute;

    private sealed record RequiredProductIdRoute(int ProductId) : AppRoute;

    private sealed record ProductSlugRoute(string Slug) : AppRoute;

    private readonly record struct SlugValue(string Value);

    private sealed record CustomSlugRoute(SlugValue Slug) : AppRoute;

    private interface IDeclaredRouteValue
    {
        string Value { get; }
    }

    private sealed record DeclaredRouteValue(string Value) : IDeclaredRouteValue;

    private sealed record ConventionDeclaredCodecRoute(
        IDeclaredRouteValue Id,
        IDeclaredRouteValue? Filter = null,
        IReadOnlyList<IDeclaredRouteValue>? Tags = null) : AppRoute;

    private abstract class DeclaredRouteValueBase(string value)
    {
        public string Value { get; } = value;
    }

    private sealed class ConcreteDeclaredRouteValue(string value) : DeclaredRouteValueBase(value);

    private sealed record ExplicitDeclaredCodecRoute(
        DeclaredRouteValueBase Id,
        DeclaredRouteValueBase? Filter = null,
        IReadOnlyList<DeclaredRouteValueBase>? Tags = null) : AppRoute;

    private sealed record ExplicitRuntimeScalarCodecRoute(
        IDeclaredRouteValue Id,
        DeclaredRouteValueBase? Filter = null) : AppRoute;

    private sealed record ExplicitRuntimeCollectionCodecRoute(
        List<object?>? ObjectValues = null,
        IReadOnlyList<IDeclaredRouteValue?>? InterfaceValues = null) : AppRoute;

    private sealed record ExplicitDeclaredCodecPrecedenceRoute(
        IDeclaredRouteValue Id,
        IReadOnlyList<IDeclaredRouteValue?>? Values = null) : AppRoute;

    private sealed record DocsRoute(string Path) : AppRoute;

    private sealed record DocsIndexRoute : AppRoute;

    private sealed record CartRoute : AppRoute;

    private sealed record SearchRoute(string? LastTag, IReadOnlyList<string> Tags) : AppRoute;

    private sealed record QueryFormattingRoute(IReadOnlyList<string?>? Tags, string? Filter) : AppRoute;

    private sealed record ValueRoute(string Value) : AppRoute;

    private record BasePolymorphicRoute : AppRoute;

    private sealed record DerivedPolymorphicRoute : BasePolymorphicRoute;

    private sealed record ThrowingGetterRoute : AppRoute
    {
        private readonly string _name;

        public ThrowingGetterRoute(string name = "sample") => _name = name;

        public InvalidOperationException? GetterException { get; init; }

        public string Name => GetterException is null ? _name : throw GetterException;
    }

    private sealed record ValidatedNameRoute : AppRoute
    {
        public ValidatedNameRoute(string name)
        {
            Name = name switch
            {
                "invalid" => throw new FormatException("The route name is invalid."),
                "fault" => throw new ArgumentOutOfRangeException(nameof(name)),
                _ => name
            };
        }

        public string Name { get; }
    }

    private sealed record ConventionProductRoute(string StoreId, int ProductId, string? Variant = null) : AppRoute;

    private sealed record ConventionDefaultedQueryRoute(string StoreId, int Page = 1) : AppRoute;

    private sealed record ConventionCollectionQueryRoute(
        int[]? ArrayValues = null,
        IEnumerable<int>? EnumerableValues = null,
        IReadOnlyCollection<int>? ReadOnlyCollectionValues = null,
        IReadOnlyList<int>? ReadOnlyListValues = null,
        ICollection<int>? CollectionValues = null,
        IList<int>? ListInterfaceValues = null,
        List<int>? ListValues = null) : AppRoute;

    private sealed record ConventionCustomCollectionRoute(
        IReadOnlyList<SlugValue>? Values = null) : AppRoute;

    private sealed record ConventionNullableCollectionRoute(
        IReadOnlyList<int?>? Values = null) : AppRoute;

    private sealed record ConventionNestedCollectionRoute(
        IReadOnlyList<string[]>? Values = null) : AppRoute;

    private sealed record ConventionMatrixCollectionRoute(
        int[,]? Values = null) : AppRoute;

    private sealed record ConventionSetCollectionRoute(
        HashSet<string>? Values = null) : AppRoute;

    private sealed record ConventionLegacyCollectionRoute(
        System.Collections.ArrayList? Values = null) : AppRoute;

    private sealed record MismatchedCollectionQueryRoute : AppRoute
    {
        public MismatchedCollectionQueryRoute(List<int>? values = null)
        {
            Values = values;
        }

        public IReadOnlyList<int>? Values { get; }
    }

    private sealed record ExplicitCollectionShapeRoute(
        int[,] Matrix,
        HashSet<string> Set,
        IReadOnlyList<int?> Nullable,
        IReadOnlyList<string[]> Nested) : AppRoute;

    private sealed record ConventionQueryRoute(
        string StoreId,
        string? MissionId = null,
        string? CoverImageDraftId = null) : AppRoute;

    private sealed record ConventionAcronymQueryRoute(string Value, string? QRValue = null) : AppRoute;

    private sealed record RequiredReferenceQueryRoute(string StoreId, string Variant) : AppRoute;

    private sealed record RequiredValueQueryRoute(string StoreId, int Page) : AppRoute;

#nullable disable
    private sealed record ObliviousQueryRoute(string StoreId, string Variant) : AppRoute;
#nullable restore

    private sealed record MissingPathMemberRoute(string Id) : AppRoute;

    private sealed record SlugRoute(string Value) : AppRoute;

    private sealed record CultureRoute(string? Culture) : AppRoute;

    private sealed record LeftConstrainedRoute(string Value) : AppRoute;

    private sealed record RightConstrainedRoute(string Value) : AppRoute;

    private sealed record NewProductRoute : AppRoute;

    private sealed record NoUsableConstructorRoute(string Value, string Extra) : AppRoute;

    private sealed record RequiredTitleRoute(int Id) : AppRoute
    {
        public required string Title { get; init; }
    }

    private abstract record RouteWithRequiredField : AppRoute
    {
        public required string Title;
    }

    private sealed record InheritedTitleRoute : RouteWithRequiredField
    {
        public int Id { get; }
        public string? Section { get; }

        [SetsRequiredMembers]
        public InheritedTitleRoute(int id, string? section = null) =>
            (Id, Section, Title) = (id, section, section ?? "Default");

        public InheritedTitleRoute(int id, object? other = null) => Id = id;

        public InheritedTitleRoute(int id, string section, int extra = 0) => (Id, Section) = (id, section);
    }

    private sealed record ModuleRoute(string Value) : AppRoute;

    [Flags]
    private enum RoutePermission
    {
        Read = 1,
        Write = 2
    }

    private enum SimpleStatus
    {
        Open = 1
    }

    private sealed record PermissionRoute(RoutePermission Permissions) : AppRoute;

    private sealed record StatusRoute(SimpleStatus Status) : AppRoute;

    private sealed class ModuleRoutes : IRouteTableModule
    {
        public void MapRoutes(RouteTableBuilder routes)
        {
            routes.MapRoute<ModuleRoute>("/modules/{value}");
        }
    }

    private static readonly RouteMetadataKey<string> MissionIdMetadata = new("missionId");

    private static readonly RouteMetadataKey<string> CampaignMetadata = new("campaign");

    private static readonly RouteMetadataKey<int> RankMetadata = new("rank");

    private static bool IsSlug(string value)
    {
        return value.Length is > 0 and <= 80 &&
               value.All(ch => char.IsLower(ch) || char.IsDigit(ch) || ch == '-');
    }

    private static bool IsSku(string value)
    {
        return value.Length > 0 &&
               value.All(ch => char.IsUpper(ch) || char.IsDigit(ch) || ch == '-');
    }

    private static bool IsCultureCode(string value)
    {
        return value.Length == 5 &&
               char.IsLower(value[0]) &&
               char.IsLower(value[1]) &&
               value[2] == '-' &&
               char.IsUpper(value[3]) &&
               char.IsUpper(value[4]);
    }
}
