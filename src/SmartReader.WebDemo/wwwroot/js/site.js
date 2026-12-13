$(document).ready(function () {
    $("#inputForm").submit(function () {
        analyze();
        return false;
    });
});

function analyze() {
    $.get("/home/analyze", { url: $("#inputUrl").val() })
        .done(function (data) {
            if (data.error) {
                $("#articleContentHtml").empty();
                $("#articleContentText").text(data.error);
                return;
            }
            $("#articleContentHtml").empty();
            $("#articleContentHtml").html(data.content);
            $("#articleContentText").empty();
            $("#articleContentText").text(data.textContent);
            $("#readerable").text(data.isReadable);
            $("#title").text(data.title);
            $("#dir").text(data.dir);
            $("#image").text(data.featuredImage);
            $("#byline").text(data.byline);
            $("#author").text(data.author);
            $("#publicationDate").text(data.publicationDate);
            $("#language").text(data.language);
            $("#length").text(data.length);
            $("#excerpt").text(data.excerpt);
            $("#timeToRead").text(data.timeToRead);
            $("#images").text(data.images);
        })
        .fail(function (xhr) {
            $("#articleContentText").text("Request failed (HTTP " + xhr.status + ").");
        });
}
