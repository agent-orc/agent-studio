using System.Globalization;

namespace AgentStudio.TeamMembers;

internal static class TeamMemberNames
{
    internal static bool IsValid(string? value) =>
        value?.Trim() is { Length: >= 1 and <= 200 } name && !name.Any(char.IsControl);

    internal static string Next(TeamMemberNamingStrategy strategy, string role, string place, HashSet<string> used, Random? random = null)
    {
        if (strategy.Kind == "V1")
        {
            for (var number = 1; ; number++)
            {
                var label = number == 1 ? role : $"{role} {number.ToString(CultureInfo.InvariantCulture)}";
                var name = $"{label} · {place}";
                if (!used.Contains(name)) return name;
            }
        }

        IEnumerable<string> preferred = strategy.Kind switch
        {
            "V3" => Neutral.Where(name => name.StartsWith(role[..1], StringComparison.OrdinalIgnoreCase)),
            "V4" => Themes[strategy.Theme!],
            "V5" => strategy.Names!.Select(name => name.Trim().Normalize()),
            _ => [],
        };
        var unused = preferred.Where(name => !used.Contains(name));
        if (strategy is { Kind: "V5", Order: "random" })
        {
            var choices = unused.ToArray();
            if (choices.Length != 0) return choices[(random ?? Random.Shared).Next(choices.Length)];
        }
        else if (unused.FirstOrDefault() is { } first)
        {
            return first;
        }

        var available = Neutral.FirstOrDefault(name => !used.Contains(name));
        if (available is not null) return available;
        for (var number = 2; ; number++)
        foreach (var firstName in Neutral)
        {
            var name = $"{firstName} {number.ToString(CultureInfo.InvariantCulture)}";
            if (!used.Contains(name)) return name;
        }
    }

    private static string[] Names(string list) => list.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries);

    // Usage varies by language and region. These given names have usage across genders.
    internal static readonly IReadOnlyList<string> Neutral = Names("""
        Quinn Avery Alex Riley Jordan Casey Morgan Taylor Rowan Jamie
        Kai Ari Robin Cameron Charlie Reese Parker Sage River Sky
        Sam Eden Hayden Emerson Finley Dakota Shiloh Sidney Drew Peyton
        Blake Blair Devin Remy Jules Marlowe Cory Dana Ellis Frankie
        Lennon Marley Noel Phoenix Rory Scout Shannon Spencer Tatum Terry
        Toni Tracy Wren Addison Arden Ariel Ashley Aubrey Auden Bailey
        Bellamy Billie Bowie Brighton Brooklyn Campbell Carey Carson Channing Clarke
        Corey Dallas Darby Darcy Daryl Delaney Denver Desi Dominique Dylan
        Easton Elliott Emery Erin Fallon Fernley Francis Garland Glenn Gray
        Hadley Harley Harper Haven Hollis Hunter Indigo Jackie Jesse Jody
        Joey Joss Justice Kacey Kelly Kendall Kerry Kit Kiran Lane
        Lee Lennox Leslie Linden Logan Loren Lou Mackenzie Madison
        Marion Mason Micah Milan Monroe Murphy Oakley Ocean Ollie Onyx
        Page Paris Pat Perry Presley Rain Reagan Regan Ren Ridley
        Ripley Roan Ronnie Roux Royal Ryan Salem Sasha Sawyer Shea
        Sheridan Shia Sloan Sol Sonny Sterling Stevie Storm Sunny Sutton
        Teagan Tierney Toby True Tyler Val Vesper West Whitney Winter
        Yael Zion Akira Aki Amani An Ariya Asa Asahi August
        Ayodele Ayomide Azaria Baran Bente Beril Bao Bumi Chen Cheng
        Chihiro Chun Dara Deniz Derya Dev Dilan Duru Eike Ekua-Kai
        Eni Enitan Eren Esen Ezra Femi Haneul Haru Hikari Hikaru
        Hinata Hiromi Hoi Iori Issey Izumi Ji Jimin Jiwon Jun
        Kaede Kanae Kazumi Kei Kim Kohaku Louison Lowen Lumi Makoto
        Min Mirai Mizuki Nao Natsuki Noe Nour Nozomi Nuru
        Oba Ola Oluchi Oyin Pema Qing Ray Riku Rio Rumi
        Rui Sacha Sade Sen Shai Shin Shion Sora
        Suzu Tai Tao Tenzin Toki Tomi Tsuki Uma Wanyu Wei
        Wen Xiao Xin Yali Yuki Yuma Yue Yun Yuu Zhen
        Zhi Ziv
        """);

    internal static readonly IReadOnlyDictionary<string, string[]> Themes = new Dictionary<string, string[]>
    {
        ["stars"] = Names("""
            Achernar Achird Acrab Acubens Adhafera Adhara Ain Aladfar Albaldah
            Albali Albireo Alchiba Alcor Alcyone Aldebaran Alderamin Aldhanab Aldhibah Aldulfin
            Alfirk Algedi Algenib Algieba Algol Algorab Alhena Alioth Aljanah Alkaid
            Alkalurops Alkes Almaak Alnair Alnasl Alnilam Alnitak Alniyat Alphard Alphecca
            Alpheratz Alrakis Alrescha Alruba Alsafi Alsciaukat Alsephina Alshain Alshat Altair
            Altais Alterf Altarf Aludra Alula Alya Ancha Angetenar Ankaa Antares
            Arcturus Arkab Arneb Arrakis Ascella Asellus Ashlesha Aspidiske Asterope Atik
            Atria Avior Azha Azmidi Baten Beemim Bellatrix Betelgeuse Biham Botein
            Canopus Capella Caph Castor Cebalrai Chara Chertan Corvus Dabih
            Dalim Deneb Denebola Diphda Dschubba Dubhe Edasich Electra Elnath
            Eltanin Enif Errai Fawaris Fomalhaut Furud Gacrux Gienah Graffias Grumium
            Hadar Hamal Hassaleh Hatysa Heze Homam Iklil Izar Jabbah Kaffal
            Kaus Keid Kochab Kraz Lesath Mahasim Maia Marfik Markab Matar
            Mebsuta Megrez Meissa Mekbuda Menkalinan Menkar Menkent Menkib Merak Merga
            Meridiana Merope Mesarthim Miaplacidus Mimosa Mintaka Mira Mirach Miram Mirfak
            Mirzam Mizar Mothallah Muliphein Muphrid Muscida Naos Nashira Nekkar
            Nihal Nunki Nusakan Okul Pavo Phact Phecda Polaris Pollux Porrima
            Procyon Propus Rasalas Regulus Rigel Rotanev Ruchbah Sabik Sadachbia
            Sadalbari Sadalmelik Sadalsuud Sadr Saiph Sargas Scheat Schedar Segin
            Shaula Shedir Sheliak Sheratan Sirius Skat Spica Suhail Sulafat Syrma
            Tabit Talitha Tania Tarazed Taygeta Tegmine Tejat Thuban Toliman Tureis
            Unukalhai Vega Wasat Wazn Wezen Yed Yildun Zaniah Zaurak Zavijava Zosma Zuben
            """),
        ["rivers"] = Names("""
            Amazon Amur Angara Araguaia Aras Arkansas Athabasca Awash Brahmaputra Burdekin
            Cauca Chambal Chenab Chindwin Chubut Colorado Columbia Cooper Cubango
            Danube Daugava Darling Desna Dnieper Dniester Don Douro Drava Durance
            Ebro Elbe Essequibo Euphrates Fraser Fly Gambia Ganges Garona Gila
            Godavari Guadiana Guadalquivir Han Havel Helmand Hudson Iguazu Ili Indus
            Inn Irrawaddy Irtysh Ishim Jhelum Jubba Kafue Kama Kapuas Kaveri
            Kolyma Kura Lamone Lena Limpopo Loire Lualaba Luangwa Mackenzie Madeira
            Magdalena Mahanadi Main Mara Marne Meander Mekong Miño Mississippi Missouri
            Murray Murrumbidgee Narmada Neva Niagara Niger Nile Ob Oder Ohio
            Oka Okavango Olenyok Orange Orinoco Ottawa Ouse Padma Paraná Parnaíba
            Peace Pecos Pechora Piave Pilcomayo Po Platte Purus Ravi Red
            Rhine Rhône Rio-Negro Rioni Rupel Saale Sava Scheldt Seine Senegal
            Severn Shannon Shire Snake Somme Songhua Spree Sutlej Tagus Tapajós
            Tarim Terek Thames Tiber Tigris Tocantins Tone Trent Tumen Ubangi
            Ucayali Ural Uruguay Vaal Vardar Vistula Volga Vltava Volta Waikato
            Warta Weser Willamette Xingu Yamuna Yangtze Yazoo Yenisei Yukon Zambezi
            """),
        ["minerals"] = Names("""
            Quartz Acanthite Actinolite Adamite Aegirine Akermanite Albite Allanite Almandine Alunite
            Analcime Anatase Andalusite Andesine Andradite Anglesite Anhydrite Ankerite Annite Antigorite
            Apatite Aragonite Argentite Arsenopyrite Atacamite Augite Aurichalcite Axinite Azurite Barite
            Bastnasite Beryl Biotite Bixbyite Boehmite Bornite Borax Brucite Bytownite Calcite
            Carnallite Cassiterite Celestine Cerussite Chabazite Chalcedony Chalcocite Chalcopyrite Chamosite Chrysoberyl
            Chrysocolla Chrysotile Cinnabar Clinochlore Clinoptilolite Colemanite Columbite Cordierite Corundum Covellite
            Crocoite Cuprite Danburite Datolite Diopside Dioptase Dolomite Dumortierite Ekanite Enargite
            Enstatite Epidote Epsomite Euclase Fayalite Ferrihydrite Fluorapatite Fluorite Forsterite Freibergite
            Galena Gibbsite Glauconite Glaucophane Goethite Graphite Grossular Gypsum Halite Halloysite
            Harmotome Hematite Hemimorphite Hercynite Heulandite Hiddenite Hornblende Howlite Hydroboracite Hydromagnesite
            Ilmenite Jadeite Jarosite Kaolinite Kyanite Labradorite Lazulite Lazurite Lepidolite Leucite
            Limonite Ludlamite Magnesite Magnetite Malachite Marcasite Microcline Mimetite Mirabilite Molybdenite
            Monazite Montmorillonite Muscovite Natrolite Nepheline Nephrite Nosean Olivine Omphacite Orthoclase
            Palygorskite Pargasite Pectolite Pentlandite Periclase Perovskite Petalite Phenakite Phlogopite Plagioclase
            Polyhalite Prehnite Pumpellyite Pyrite Pyrolusite Pyromorphite Pyrope Realgar Rhodochrosite Rhodonite
            Rutile Sanidine Scapolite Schorl Scolecite Sericite Siderite Sillimanite Smithsonite Sodalite
            Spessartine Sphalerite Spinel Spodumene Staurolite Stibnite Stilbite Strontianite Sulfur Sylvite
            Talc Tantalite Tennantite Tetrahedrite Titanite Topaz Tourmaline Tremolite Tridymite Turquoise
            Ulexite Uraninite Uvarovite Vanadinite Variscite Vesuvianite Vivianite Wardite Wavellite Weddellite
            Willemite Witherite Wollastonite Wulfenite Zircon Zoisite
            """),
    };
}
