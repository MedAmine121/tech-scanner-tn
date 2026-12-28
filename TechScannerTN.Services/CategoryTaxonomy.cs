using System;
using System.Collections.Generic;
using System.Text.RegularExpressions;

namespace Hi_Trade.Services;

internal sealed record CanonicalCategoryDefinition(
    string Name,
    string Slug,
    CanonicalCategoryDefinition? Parent = null);

/// <summary>
/// Maps retailer-specific category names (MyTek, TunisiaNet, SpaceNet) to a unified
/// hierarchical catalog taxonomy with proper parent categories and accent-safe slugs.
/// </summary>
internal static partial class CategoryTaxonomy
{
    private static readonly CanonicalCategoryDefinition Informatique = new("Informatique", "informatique");
    private static readonly CanonicalCategoryDefinition Telephonie = new("Téléphonie", "telephonie");
    private static readonly CanonicalCategoryDefinition ImageEtSon = new("Image & Son", "image-et-son");
    private static readonly CanonicalCategoryDefinition Impression = new("Impression", "impression");
    private static readonly CanonicalCategoryDefinition Gaming = new("Gaming", "gaming");
    private static readonly CanonicalCategoryDefinition Electromenager = new("Électroménager", "electromenager");
    private static readonly CanonicalCategoryDefinition Securite = new("Sécurité & Surveillance", "securite-surveillance");
    private static readonly CanonicalCategoryDefinition Bureautique = new("Bureautique", "bureautique");

    // Child categories under canonical roots
    private static readonly CanonicalCategoryDefinition[] CanonicalCategories =
    [
        // Informatique
        new("Ordinateurs portables", "ordinateurs-portables", Informatique),
        new("PC Portable Gamer", "pc-portable-gamer", Informatique),
        new("PC de bureau", "pc-de-bureau", Informatique),
        new("PC Gamer", "pc-gamer", Informatique),
        new("Composants PC", "composants-pc", Informatique),
        new("Cartes graphiques", "cartes-graphiques", Informatique),
        new("Processeurs", "processeurs", Informatique),
        new("Cartes mères", "cartes-meres", Informatique),
        new("Mémoires RAM", "memoires-ram", Informatique),
        new("Stockage", "stockage", Informatique),
        new("SSD", "ssd", Informatique),
        new("Disques durs", "disques-durs", Informatique),
        new("Alimentations PC", "alimentations-pc", Informatique),
        new("Boîtiers PC", "boitiers-pc", Informatique),
        new("Refroidissement PC", "refroidissement-pc", Informatique),
        new("Périphériques", "peripheriques", Informatique),
        new("Claviers", "claviers", Informatique),
        new("Souris", "souris", Informatique),
        new("Écrans", "ecrans", Informatique),
        new("Réseaux", "reseaux", Informatique),
        new("Routeurs & Modems", "routeurs-modems", Informatique),
        new("Accessoires informatiques", "accessoires-informatiques", Informatique),
        new("Sacs & Sacoches PC", "sacs-sacoches-pc", Informatique),
        new("Onduleurs & Multiprises", "onduleurs-multiprises", Informatique),
        new("Logiciels", "logiciels", Informatique),
        new("Serveurs", "serveurs", Informatique),

        // Téléphonie
        new("Smartphones", "smartphones", Telephonie),
        new("Téléphones fixes", "telephones-fixes", Telephonie),
        new("Tablettes", "tablettes", Telephonie),
        new("Montres connectées", "montres-connectees", Telephonie),
        new("Accessoires téléphone", "accessoires-telephone", Telephonie),
        new("Chargeurs & Câbles", "chargeurs-cables", Telephonie),
        new("Power Banks", "power-banks", Telephonie),

        // Image & Son
        new("Téléviseurs", "televiseurs", ImageEtSon),
        new("Casques & Écouteurs", "casques-ecouteurs", ImageEtSon),
        new("Haut-parleurs & Enceintes", "haut-parleurs-enceintes", ImageEtSon),
        new("Barres de son", "barres-de-son", ImageEtSon),
        new("Microphones", "microphones", ImageEtSon),
        new("Webcams", "webcams", ImageEtSon),
        new("Projecteurs", "projecteurs", ImageEtSon),
        new("Appareils photo", "appareils-photo", ImageEtSon),

        // Impression
        new("Imprimantes", "imprimantes", Impression),
        new("Scanners", "scanners", Impression),
        new("Consommables", "consommables", Impression),
        new("Photocopieurs", "photocopieurs", Impression),

        // Gaming
        new("Consoles de jeux", "consoles-de-jeux", Gaming),
        new("Manettes & Accessoires gaming", "manettes-accessoires-gaming", Gaming),
        new("Chaises gamer", "chaises-gamer", Gaming),
        new("Bureaux gamer", "bureaux-gamer", Gaming),
        new("Jeux vidéo", "jeux-video", Gaming),

        // Sécurité
        new("Caméras de surveillance", "cameras-surveillance", Securite),
        new("Enregistreurs DVR & NVR", "enregistreurs-dvr-nvr", Securite),
        new("Alarmes & Contrôle d'accès", "alarmes-controle-acces", Securite),

        // Électroménager
        new("Climatiseurs", "climatiseurs", Electromenager),
        new("Réfrigérateurs", "refrigerateurs", Electromenager),
        new("Lave-linge", "lave-linge", Electromenager),
        new("Aspirateurs", "aspirateurs", Electromenager),
        new("Petit électroménager", "petit-electromenager", Electromenager),

        // Bureautique
        new("Fournitures de bureau", "fournitures-de-bureau", Bureautique),
        new("Mobilier de bureau", "mobilier-de-bureau", Bureautique)
    ];

    private static readonly Dictionary<string, CanonicalCategoryDefinition> AliasMap = BuildAliasMap();

    public static CanonicalCategoryDefinition? Resolve(string? rawCategory, string? parentCategoryName = null)
    {
        if (string.IsNullOrWhiteSpace(rawCategory))
        {
            return null;
        }

        var cleanName = CollapseWhitespace(rawCategory);
        var normalized = CategoryCrawlFilter.NormalizeLabel(cleanName);

        if (AliasMap.TryGetValue(normalized, out var matched))
        {
            return matched;
        }

        CanonicalCategoryDefinition? parent = null;
        if (!string.IsNullOrWhiteSpace(parentCategoryName))
        {
            var cleanParent = CollapseWhitespace(parentCategoryName);
            var normalizedParent = CategoryCrawlFilter.NormalizeLabel(cleanParent);
            if (!string.IsNullOrWhiteSpace(normalizedParent) && normalizedParent != normalized)
            {
                parent = AliasMap.TryGetValue(normalizedParent, out var matchedParent)
                    ? matchedParent
                    : new CanonicalCategoryDefinition(cleanParent, SlugHelper.GenerateSlug(cleanParent, "category"));
            }
        }

        return new CanonicalCategoryDefinition(cleanName, SlugHelper.GenerateSlug(cleanName, "category"), parent);
    }

    private static Dictionary<string, CanonicalCategoryDefinition> BuildAliasMap()
    {
        var map = new Dictionary<string, CanonicalCategoryDefinition>(StringComparer.Ordinal);

        void Register(CanonicalCategoryDefinition def, params string[] aliases)
        {
            map.TryAdd(CategoryCrawlFilter.NormalizeLabel(def.Name), def);
            foreach (var alias in aliases)
            {
                var key = CategoryCrawlFilter.NormalizeLabel(alias);
                if (!string.IsNullOrEmpty(key))
                {
                    map[key] = def;
                }
            }
        }

        // Root categories
        Register(Informatique, "informatique", "high tech", "univers informatique", "materiel informatique");
        Register(Telephonie, "telephonie", "telephone", "telephones", "telephonie et tablette", "telephonie tablette", "mobile");
        Register(ImageEtSon, "image et son", "image son", "audio et video", "tv son", "son", "audio", "video");
        Register(Impression, "impression", "imprimantes et consommables", "impression et consommables", "impressions");
        Register(Gaming, "gaming", "jeux video et consoles", "univers gaming", "gamer");
        Register(Electromenager, "electromenager", "electro menager", "gros electromenager", "maison");
        Register(Securite, "securite", "securite et surveillance", "videosurveillance", "video surveillance");
        Register(Bureautique, "bureautique", "bureau", "papeterie");

        CanonicalCategoryDefinition BySlug(string slug)
        {
            foreach (var c in CanonicalCategories)
            {
                if (c.Slug == slug) return c;
            }
            throw new InvalidOperationException($"Unknown canonical category slug: {slug}");
        }

        // Informatique children
        Register(BySlug("ordinateurs-portables"),
            "pc portable", "pc portables", "ordinateur portable", "ordinateurs portables",
            "ordinateur portables", "laptop", "laptops", "notebook", "notebooks", "ultrabook", "ultrabooks",
            "pc portable pro", "pc portables pro", "pc portable bureautique", "pc portable etudiant",
            "macbook", "macbooks");
        Register(BySlug("pc-portable-gamer"),
            "pc portable gamer", "pc portables gamer", "pc gamer portable", "ordinateur portable gamer",
            "laptop gamer", "laptop gaming", "pc portable gaming", "pc portables gaming");
        Register(BySlug("pc-de-bureau"),
            "pc de bureau", "ordinateur de bureau", "ordinateurs de bureau", "desktop", "desktops",
            "pc bureautique", "pc tout en un", "all in one", "pc all in one", "mini pc", "unite centrale",
            "station de travail", "workstation", "imac");
        Register(BySlug("pc-gamer"),
            "pc gamer", "pc gaming", "pc de bureau gamer", "pc de bureau gaming", "ordinateur gamer",
            "configuration gamer", "config gamer", "tour gamer", "setup gamer");
        Register(BySlug("composants-pc"),
            "composant", "composants", "composant informatique", "composants informatiques",
            "composant pc", "composants pc", "piece detachee pc", "pieces pc");
        Register(BySlug("cartes-graphiques"),
            "carte graphique", "cartes graphiques", "gpu", "graphics card", "graphics cards", "vga");
        Register(BySlug("processeurs"),
            "processeur", "processeurs", "cpu", "processor", "processors");
        Register(BySlug("cartes-meres"),
            "carte mere", "cartes meres", "motherboard", "motherboards");
        Register(BySlug("memoires-ram"),
            "memoire ram", "memoires ram", "ram", "barrette memoire", "barrettes memoire",
            "memoire pc", "memoire vive");
        Register(BySlug("stockage"),
            "stockage", "storage", "cle usb", "cles usb", "carte memoire", "cartes memoire",
            "stockage externe", "stockage interne", "nas");
        Register(BySlug("ssd"),
            "ssd", "disque ssd", "disques ssd", "disque dur ssd", "disques durs ssd", "nvme", "ssd nvme", "ssd interne", "ssd externe");
        Register(BySlug("disques-durs"),
            "disque dur", "disques durs", "hdd", "disque dur externe", "disque dur interne", "disques durs externes", "disques durs internes");
        Register(BySlug("alimentations-pc"),
            "alimentation", "alimentations", "alimentation pc", "alimentations pc", "bloc d alimentation", "bloc alimentation", "psu");
        Register(BySlug("boitiers-pc"),
            "boitier", "boitiers", "boitier pc", "boitiers pc", "boitier gamer", "boitiers gamer");
        Register(BySlug("refroidissement-pc"),
            "refroidissement", "refroidissement pc", "ventirad", "watercooling", "ventilateur pc", "ventilateurs pc", "pate thermique", "refroidisseur pc");
        Register(BySlug("peripheriques"),
            "peripherique", "peripheriques", "peripherique pc", "peripheriques pc", "peripheriques et accessoires");
        Register(BySlug("claviers"),
            "clavier", "claviers", "clavier gamer", "claviers gamer", "clavier pc", "clavier sans fil", "keyboard", "keyboards");
        Register(BySlug("souris"),
            "souris", "souris gamer", "souris pc", "souris sans fil", "mouse", "mice", "tapis de souris", "pack clavier souris", "clavier et souris");
        Register(BySlug("ecrans"),
            "ecran", "ecrans", "ecran pc", "ecrans pc", "moniteur", "moniteurs", "ecran gamer", "ecrans gamer", "ecran gaming", "monitor", "monitors");
        Register(BySlug("reseaux"),
            "reseau", "reseaux", "network", "networking", "switch", "switches", "switch reseau",
            "point d acces", "repeteur wifi", "cable reseau", "cables reseau", "carte reseau", "adaptateur wifi");
        Register(BySlug("routeurs-modems"),
            "routeur", "routeurs", "modem", "modems", "routeur wifi", "routeur 4g", "modem routeur", "box wifi", "wifi mesh");
        Register(BySlug("accessoires-informatiques"),
            "accessoire informatique", "accessoires informatiques", "accessoires pc", "accessoire pc", "hub usb", "station d accueil", "dock", "cables et adaptateurs");
        Register(BySlug("sacs-sacoches-pc"),
            "sac pc", "sacoche pc", "sacoches pc", "sac a dos pc", "sacs a dos pc", "sacoche", "sacoches", "housse pc");
        Register(BySlug("onduleurs-multiprises"),
            "onduleur", "onduleurs", "ups", "multiprise", "multiprises", "parafoudre", "stabilisateur");
        Register(BySlug("logiciels"),
            "logiciel", "logiciels", "antivirus", "licence", "systeme d exploitation", "office", "software");
        Register(BySlug("serveurs"),
            "serveur", "serveurs", "server", "servers", "baie de brassage", "rack");

        // Téléphonie children
        Register(BySlug("smartphones"),
            "smartphone", "smartphones", "telephone portable", "telephones portables",
            "gsm", "mobile", "mobiles", "iphone", "smartphone android", "telephones mobiles");
        Register(BySlug("telephones-fixes"),
            "telephone fixe", "telephones fixes", "fixe", "sans fil dect", "telephone sans fil");
        Register(BySlug("tablettes"),
            "tablette", "tablettes", "tablette tactile", "tablettes tactiles", "ipad", "tablet", "tablets", "tablette graphique");
        Register(BySlug("montres-connectees"),
            "montre connectee", "montres connectees", "smartwatch", "smartwatches", "bracelet connecte", "bracelets connectes", "apple watch");
        Register(BySlug("accessoires-telephone"),
            "accessoire telephone", "accessoires telephone", "accessoires smartphone", "accessoire smartphone",
            "accessoires telephonie", "coque", "coques", "etui", "protection ecran", "verre trempe");
        Register(BySlug("chargeurs-cables"),
            "chargeur", "chargeurs", "chargeur telephone", "cable usb", "cables usb", "chargeur rapide", "chargeur sans fil", "adaptateur secteur");
        Register(BySlug("power-banks"),
            "power bank", "power banks", "powerbank", "batterie externe", "batteries externes");

        // Image & Son children
        Register(BySlug("televiseurs"),
            "tv", "teles", "tele", "televiseur", "televiseurs", "smart tv", "tv led", "tv qled", "tv oled", "tv 4k", "television", "televisions");
        Register(BySlug("casques-ecouteurs"),
            "casque", "casques", "casque audio", "casque gamer", "casques gamer", "ecouteur", "ecouteurs",
            "ecouteurs bluetooth", "ecouteurs sans fil", "airpods", "earbuds", "headset", "headsets", "kit pieton");
        Register(BySlug("haut-parleurs-enceintes"),
            "haut parleur", "haut parleurs", "haut parleurs pc", "enceinte", "enceintes",
            "enceinte bluetooth", "enceintes bluetooth", "baffle", "baffles", "speaker", "speakers");
        Register(BySlug("barres-de-son"),
            "barre de son", "barres de son", "soundbar", "home cinema");
        Register(BySlug("microphones"),
            "microphone", "microphones", "micro", "micros", "micro gamer", "micro streaming");
        Register(BySlug("webcams"),
            "webcam", "webcams", "camera pc", "camera visio");
        Register(BySlug("projecteurs"),
            "videoprojecteur", "videoprojecteurs", "video projecteur", "projecteur", "projecteurs", "ecran de projection");
        Register(BySlug("appareils-photo"),
            "appareil photo", "appareils photo", "photo", "camera", "camera sport", "action cam", "objectif", "reflex", "hybride");

        // Impression children
        Register(BySlug("imprimantes"),
            "imprimante", "imprimantes", "imprimante laser", "imprimante jet d encre", "imprimante multifonction",
            "imprimante thermique", "imprimante ticket", "printer", "printers", "traceur");
        Register(BySlug("scanners"),
            "scanner", "scanners", "douchette", "lecteur code barre");
        Register(BySlug("consommables"),
            "consommable", "consommables", "cartouche", "cartouches", "cartouche d encre", "cartouches d encre",
            "toner", "toners", "encre", "bouteille d encre", "ruban", "papier photo");
        Register(BySlug("photocopieurs"),
            "photocopieur", "photocopieurs", "copieur");

        // Gaming children
        Register(BySlug("consoles-de-jeux"),
            "console", "consoles", "console de jeux", "consoles de jeux", "console de jeu",
            "ps5", "ps4", "playstation", "xbox", "nintendo", "nintendo switch");
        Register(BySlug("manettes-accessoires-gaming"),
            "manette", "manettes", "manette de jeu", "joystick", "volant gaming", "accessoire gaming",
            "accessoires gaming", "accessoire gamer", "accessoires gamer", "accessoires console");
        Register(BySlug("chaises-gamer"),
            "chaise gamer", "chaises gamer", "fauteuil gamer", "fauteuils gamer", "chaise gaming", "siege gamer");
        Register(BySlug("bureaux-gamer"),
            "bureau gamer", "bureaux gamer", "bureau gaming");
        Register(BySlug("jeux-video"),
            "jeu video", "jeux video", "jeux", "jeux ps5", "jeux ps4", "jeux switch", "jeux xbox");

        // Sécurité children
        Register(BySlug("cameras-surveillance"),
            "camera de surveillance", "cameras de surveillance", "camera surveillance", "camera ip", "camera wifi", "kit surveillance", "cctv");
        Register(BySlug("enregistreurs-dvr-nvr"),
            "dvr", "nvr", "enregistreur", "enregistreurs", "xvr");
        Register(BySlug("alarmes-controle-acces"),
            "alarme", "alarmes", "systeme d alarme", "controle d acces", "pointeuse", "interphone", "visiophone");

        // Électroménager children
        Register(BySlug("climatiseurs"),
            "climatiseur", "climatiseurs", "climatisation", "clim", "ventilateur", "chauffage");
        Register(BySlug("refrigerateurs"),
            "refrigerateur", "refrigerateurs", "frigo", "congelateur", "congelateurs", "combiner");
        Register(BySlug("lave-linge"),
            "lave linge", "machine a laver", "seche linge", "lave vaisselle");
        Register(BySlug("aspirateurs"),
            "aspirateur", "aspirateurs", "aspirateur robot", "aspirateur balai", "nettoyeur");
        Register(BySlug("petit-electromenager"),
            "petit electromenager", "cafetiere", "machine a cafe", "micro onde", "micro ondes",
            "four", "friteuse", "air fryer", "mixeur", "blender", "robot culinaire", "fer a repasser", "bouilloire", "grille pain");

        // Bureautique children
        Register(BySlug("fournitures-de-bureau"),
            "fourniture de bureau", "fournitures de bureau", "fournitures scolaires", "destructeur de papier", "calculatrice", "caisse enregistreuse");
        Register(BySlug("mobilier-de-bureau"),
            "mobilier de bureau", "chaise de bureau", "fauteuil de bureau", "bureau");

        return map;
    }

    private static string CollapseWhitespace(string value) =>
        WhitespaceRegex().Replace(value.Trim(), " ");

    [GeneratedRegex(@"\s+", RegexOptions.CultureInvariant)]
    private static partial Regex WhitespaceRegex();
}
