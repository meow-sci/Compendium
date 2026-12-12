using Brutal.ImGuiApi;
using Brutal.ImGuiApi.Extensions;
using Brutal.Numerics;
using HarmonyLib;
using KSA;
using ModMenu;
using StarMap.API;
using System.Numerics;
using System.Text;
using ImGui = Brutal.ImGuiApi.ImGui;

namespace Compendium
{
    [StarMapMod]
    public partial class Compendium
    {
        private static string? dllDir;
        private static float fontSizeCurrent = 30f;
        private static float windowOpacity = 1.0f;
        private static bool CompendiumWindow = true;
        private static int selectedFontIndex = 0;
        private static int previousFontIndex = -1;
        private static int selectedCategoryIndex = -1;
        private static string selectedCategoryKey = "None";
        private static string showWindow = "None"; // "None", "Category", "Celestial", "Group", "Terms"
        private static bool showFontSettings = false;
        private static Dictionary<string, bool>? showOrbitGroupColor;
        // private static bool showVesselDropdown = false;
        private static string selectedCelestialId = "Compendium Astronomicals Database";
        private static string? selectedOrbitGroupKey = null;
        private static string? selectedOrbitGroupParentBodyKey = null;
        private static float mainContentWidth = 400f;
        private static List<string> categoryKeys = new List<string>();
        //private static string justSelected = "";
        private static Dictionary<string, CompendiumData> bodyJsonDict = new Dictionary<string, CompendiumData>();
        private static string? parentDir;
        private static bool processedBodyJsonDict = false;
        private static readonly float2 defaultWindowPos = new float2(700f, 350f);
        private static readonly float2 defaultWindowSize = new float2(1500f, 1200f);
        private static Celestial? atmosphereGraphCelestial;
        private static bool showAtmosphereDensityWindow;
        private static float atmosphereGraphSelectedAltitudeKm;
        private static int atmosphereGraphPressureUnitIndex = 1;
        private static int atmosphereGraphTemperatureUnitIndex = 0; // 0: Kelvin, 1: Celsius, 2: Fahrenheit
        private static readonly float2 atmosphereGraphWindowSize = new float2(1250f, 1000f);
        private static bool showDensityChart = true;
        private static bool showPressureChart = true;
        private static bool showTemperatureChart = true;
        private static string? selectedVessel = null;
        private static Vehicle? selectedVesselObject = null;

        [ModMenuEntry("Compendium Window")]

        // Makes the menu entry to open/close the compendium window using ModMenu.Attributes.dll
        public static void DrawSubMenuEntry()
        {
            if (ImGui.MenuItem("Compendium Window"))
            { CompendiumWindow = !CompendiumWindow; 
            Console.WriteLine("Toggled Compendium ModMenu Window variable");
            }
        }

        internal static void DrawProgramMenu()
        {
            if (AppDomain.CurrentDomain.GetAssemblies().Any(assembly => assembly.GetName().Name == "ModMenu"))
            {
                return;
            }

            if (ImGui.MenuItem("Compendium"))
            {
                CompendiumWindow = true;
            }
        }

        [StarMapAfterGui]
        public void OnAfterUi(double dt)
        {
            PersistWindowOpenState();
            DrawBodyPointer();
            pointerWindowVisible = false;
            ImGui.SetNextWindowPos(defaultWindowPos, ImGuiCond.FirstUseEver, (float2?)null);
            ImGui.SetNextWindowSize(defaultWindowSize, ImGuiCond.FirstUseEver);

            Celestial? selectedCelestial = null;
            bool consoleStylePushed = false;
            try
            {
                RefreshSelectedVesselState();
                if (!CompendiumWindow)
                {
                    return;
                }
                // Wait for universe to be fully loaded
                if (Universe.WorldSun == null)
                {
                    if (ImGui.Begin("Compendium", ref CompendiumWindow))
                    {
                        ImGui.Text("Waiting for universe to load...");
                        ImGui.End();
                    }
                    return;
                } else if (!processedBodyJsonDict)
                {
                    AttachInfoBodyJsonDict();
                    processedBodyJsonDict = true;

                    // now that the full jsonBodyDict is processed, for debugging purposes export it as a json named "ProcessedBodyJsonDict.json" in the Compendium folder
                    //string processedJsonPath = Path.Combine(parentDir ?? "", "ProcessedBodyJsonDict.json");
                    //string processedJsonContent = JsonSerializer.Serialize(Compendium.bodyJsonDict, new JsonSerializerOptions { WriteIndented = true });
                    //File.WriteAllText(processedJsonPath, processedJsonContent);
                }
                
                // Build category tree on first render when Universe is loaded, or rebuild if it was built without celestials
                if (buttonsCatsTree == null || buttonsCatsTree.Count == 0 || !Compendium.categoriesBuiltWithCelestials || categoriesBuiltForRoot != GetSelectedRoot())
                {
                    CategoryLoader(GetSelectedRoot());
                    categoryKeys = GetCategoryKeys();
                    selectedCategoryKey = GetDefaultCategoryKey(categoryKeys);
                    selectedCategoryIndex = -1;
                    
                    // // for debugging purposes writes to console each body in each category
                    // if (buttonsCatsTree != null)
                    // {
                    //     foreach (var category in buttonsCatsTree)
                    //     {
                    //         Console.WriteLine($"Category: {category.Key}");
                    //         foreach (var parentEntry in category.Value)
                    //         {
                    //             if (parentEntry.Key == "Data") continue;
                    //             Console.WriteLine($"  Parent: {parentEntry.Key}");
                    //             var parentEntryData = (Dictionary<string, object>)parentEntry.Value;
                    //             var childrenIds = (List<string>)parentEntryData["Children"];
                    //             foreach (var childId in childrenIds)
                    //             {
                    //                 Console.WriteLine($"    Child: {childId}");
                    //             }
                    //         }
                    //     }
                    // }
                }
                
                // Get category keys if not already set
                if (categoryKeys == null || categoryKeys.Count == 0)
                {
                    categoryKeys = GetCategoryKeys();
                }

                ImGui.SetNextWindowBgAlpha(windowOpacity);
                if (!ImGui.Begin("Compendium", ref CompendiumWindow))
                {
                    ImGui.End();
                    return;
                }

                ConsoleStyle.PushWidgetStyle();
                consoleStylePushed = true;
                CaptureWindowRectForPointer();

                DrawAtmosphereDensityGraphPopup();

                
                // Get available window size
                float2 windowSize = ImGui.GetContentRegionAvail();
                
                // Main content area
                ImGui.BeginChild("MainContent", new float2(mainContentWidth, 0));
                
                if (fontNames.Length > 0)
                {
                    // Apply selected font if it changed and exists
                    if (selectedFontIndex != previousFontIndex && selectedFontIndex < fontNames.Length)
                    { previousFontIndex = selectedFontIndex; }
                    
                    // Dropdown arrow button for font settings
                    if (ImGui.ArrowButton("FontSettingsArrow", showFontSettings ? ImGuiDir.Up : ImGuiDir.Down))
                    { showFontSettings = !showFontSettings; }
                    if (ImGui.IsItemHovered())
                        {
                            ImGui.BeginTooltip();
                            ImGui.Text("Font Settings");
                            ImGui.EndTooltip();
                        }
                    ImGui.SameLine();

                    // Makes a Terms button AND a button which focuses on the Sun but make it so that it displays on the same line as the font settings arrow button, with them on the right side of the window.
                    // Make it so that the first button is the S button, and the second is the D button for Definitions/Terms (all the way on the right)
                    float buttonMWidth = ImGui.CalcTextSize(" MM ").X;
                    float buttonSWidth = ImGui.CalcTextSize(" SS ").X;
                    // a new button to focus the camera on the current vessel - does nothing if there is no controlled vessel at all, but leave the button here
                    float buttonVWidth = ImGui.CalcTextSize(" VV ").X;
                    float buttonDWidth = ImGui.CalcTextSize(" DD ").X;
                    
                    float itemSpacingX = ImGui.GetStyle().ItemSpacing.X;
                    float totalButtonWidth = buttonMWidth + buttonSWidth + buttonVWidth + buttonDWidth + itemSpacingX * 3;
                    ImGui.SetCursorPosX(ImGui.GetCursorPosX() + ImGui.GetContentRegionAvail().X - totalButtonWidth);

                    // Makes a button to make the display window go back to the original state on startup
                    if (ImGui.Button(" M ##MainButton", new float2(buttonMWidth, 0)))
                    {
                        showWindow = "None";
                        selectedCategoryIndex = -1;
                        selectedCategoryKey = "None";
                        Compendium.selectedCelestial = null;
                        selectedCelestialId = "Compendium Astronomicals Database";
                        selectedOrbitGroupKey = null;
                        selectedOrbitGroupParentBodyKey = null;
                    }
                    if (ImGui.IsItemHovered())
                    {
                        ImGui.BeginTooltip();
                        ImGui.Text($"Main Menu Screen");
                        ImGui.EndTooltip();
                    }
                    
                    // Makes the FC button to focus on the Sun.
                    ImGui.SameLine();
                    if (ImGui.Button(" S ##SunButton", new float2(buttonSWidth, 0)))
                    {
                        // Focus camera on the selected system's primary star / barycenter
                        var sun = GetSelectedRoot();
                        if (sun != null)
                        {
                            KSA.Universe.MoveCameraTo(sun);
                            KSA.Program.SetOrbitCamera(0.3, -0.43, 905); // azimuth, elevation, distancePower
                        }
                    }
                    if (ImGui.IsItemHovered())
                    {
                        ImGui.BeginTooltip();
                        ImGui.Text($"Focus Camera on Star - {(GetSelectedRoot() is Astronomical focusRoot ? GetBodyDisplayName(focusRoot) : "None")}");
                        ImGui.EndTooltip();
                    }
                    // V button toggles vessel picker popup
                    ImGui.SameLine();
                    if (ImGui.Button(" V ##VesselButton", new float2(buttonVWidth, 0)))
                    {
                        //showVesselDropdown = !showVesselDropdown;
                        showWindow = "vessels";
                    }
                    if (ImGui.IsItemHovered())
                    {
                        ImGui.BeginTooltip();
                        ImGui.Text("Active Vessels");
                        ImGui.EndTooltip();
                    }
                    // if (showVesselDropdown)
                    // {
                    //     ImGui.SetNextWindowPos(ImGui.GetItemRectMin() + new float2(0, ImGui.GetItemRectSize().Y), ImGuiCond.Always, (float2?)null);
                    //     if (ImGui.Begin("##VesselPicker", ref showVesselDropdown, ImGuiWindowFlags.NoDecoration | ImGuiWindowFlags.NoMove | ImGuiWindowFlags.AlwaysAutoResize | ImGuiWindowFlags.NoSavedSettings))
                    //     {
                    //         var vessels = Universe.CurrentSystem?.All.UnsafeAsList().OfType<Vehicle>().ToList();
                    //         bool foundVessels = false;

                    //         if (vessels != null)
                    //         {
                    //             foreach (var v in vessels)
                    //         {
                    //             foundVessels = true;
                    //             bool isCurrent = Program.ControlledVehicle != null && Program.ControlledVehicle.Id.ToString() == v.Id;
                                
                    //             if (isCurrent) ImGui.PushStyleColor(ImGuiCol.Text, new float4(0.4f, 1.0f, 0.4f, 1.0f));
                    //             ImString vesselLabel = new ImString(v.Id.ToString());
                    //             if (ImGui.Selectable(vesselLabel))
                    //             {
                    //                 Program.ControlledVehicle = v;
                    //                 KSA.Universe.MoveCameraTo(v);
                    //                 showVesselDropdown = false;
                    //             }
                    //             if (isCurrent) ImGui.PopStyleColor();
                    //         }
                    //         if (!foundVessels)
                    //         {
                    //             ImGui.Text("No vessels in current system");
                    //         }
                    //         }
                    //         ImGui.End();
                    //     }
                    // }




                    // Now make the D button for Definitions/Terms
                    ImGui.SameLine();
                    if (ImGui.Button(" D ##TermsButton", new float2(buttonDWidth, 0)))
                    {
                        showWindow = "Terms";
                    }
                    topRowRightEdgeX = ImGui.GetItemRectMax().X;
                    if (ImGui.IsItemHovered())
                    {
                        ImGui.BeginTooltip();
                        ImGui.Text("Definitions");
                        ImGui.EndTooltip();
                    }

                    if (showFontSettings)
                    {
                        PushTheFont(1);
                        ImGui.Text("Font Choices:");

                        // Use the full font names for display
                        string[] fontStyles = new string[fontNames.Length];
                        for (int i = 0; i < fontNames.Length; i++)
                        {
                            fontStyles[i] = fontNames[i];
                        }
                        // Makes a dropdown selection for the font styles instead of buttons
                        
                        string combinedFontStyles = string.Join("\0", fontStyles) + "\0\0";
                        ImString fontStylesImString = new ImString(combinedFontStyles);
                        ImGui.Combo(" ", ref selectedFontIndex, fontStylesImString, fontStyles.Length);
                        ImGui.Text(" ");
                        
                        ImGui.Separator();
                        ImGui.SliderFloat("Size", ref fontSizeCurrent, 16f, 46f);
                        ImGui.SliderFloat("Opacity", ref windowOpacity, 0.1f, 1.0f);
                        ImGui.Separator();
                        DrawPointerSettings();
                        ImGui.Separator();
                        PopTheFont();
                        DrawBoldSeparator(2.0f, new Vector4(1.0f, 1.0f, 1.0f, 1.0f)); // White color
                        ImGui.Text(" ");
                    }
                }
                else
                {
                    // Sets a default font if no fonts were loaded
                    ImGui.Text("No fonts found in Fonts folder - using Default font");
                }

                // Always render categories (with or without custom fonts)
                PushTheFont(1);

                if (showWindow != "vessels")
                {
                    DrawSystemSelector();
   
                // Category selection buttons
                ImGui.Text("\nAstronomicals Categories:");
                
                // Pop the large font and push smaller font for category buttons
                PopTheFont();
                PushTheFont(0.75f);
                
                // Makes the category buttons by using which keys exist in the buttonsCatsTree dictionary,
                // using the categoryKeys list made just after making buttonCatsTree
                
                List<string> sortedCategoryKeys = new List<string>(categoryKeys);
                
                
                // IF there is a category named 'Other', make sure it is the last entry - but only if it exists in sortedCategoryKeys.
                // Otherwise everything else is sorted alphabetically.
                sortedCategoryKeys.Sort();
                // If there is a Planets category, make it the first entry.
                if (sortedCategoryKeys.Contains("Planets"))
                {
                    sortedCategoryKeys.Remove("Planets");
                    sortedCategoryKeys.Insert(0, "Planets");
                }
                if (sortedCategoryKeys.Remove(StarsCategoryKey))
                {
                    sortedCategoryKeys.Insert(0, StarsCategoryKey);
                }
                if (sortedCategoryKeys.Contains("Other"))
                {
                    sortedCategoryKeys.Remove("Other");
                    sortedCategoryKeys.Add("Other");
                }

                //  After that list all of the categories listed as the list was just made.
                //  If the category is selected, set selectedCategoryKey to that key to make it's special window show.
                foreach (var categoryKey in sortedCategoryKeys)
                {
                    ImString buttonLabel = new ImString(categoryKey);
                    
                    if (ImGui.Button(buttonLabel))
                    {
                        selectedCategoryKey = categoryKey;
                        selectedCategoryIndex = sortedCategoryKeys.IndexOf(categoryKey);
                        Compendium.selectedCelestial = null;
                        selectedCelestialId = "Category";
                        selectedOrbitGroupKey = null;
                        selectedOrbitGroupParentBodyKey = null;
                        showWindow = "Category";
                    }
                }
                
                // If the button wasn't pushed and the selectedCategoryIndex is -1, set it to 0 and select the first category by default.
                if (!sortedCategoryKeys.Contains(selectedCategoryKey) && sortedCategoryKeys.Count > 0)
                {
                    selectedCategoryKey = GetDefaultCategoryKey(sortedCategoryKeys);
                }

                // Pop small font and restore large font
                PopTheFont();
                PushTheFont(1);

                ImGui.Separator();
                ImString selectedCategory = new ImString($"Category: {selectedCategoryKey}");

                ImGui.Text(" ");
                ImGui.Text(selectedCategory);
                DrawBoldSeparator(2.0f, new Vector4(1.0f, 1.0f, 1.0f, 1.0f)); // White color
                ImGui.Text(" ");

                PrintSelectedCategoryByKey(selectedCategoryKey);

                PopTheFont();
                ImGui.EndChild();
                }

                // Lists each currently active vessel, polls for active vessels and lists them in the same format that categories are made using
                if (showWindow == "vessels")
                {
                    ImGui.NewLine();
                    List<Vehicle>? allVessels = Universe.CurrentSystem?.All.UnsafeAsList().OfType<Vehicle>().ToList();
                    foreach (Vehicle vessel in allVessels ?? new List<Vehicle>())
                    {
                        // makes a 'category' button for each vessel.
                        if (ImGui.Button(vessel.Id.ToString()))
                        {
                            selectedVessel = vessel.Id.ToString();
                            RefreshSelectedVesselState();
                        }
                    }
                    // finishes the child pane like the other above does
                    PopTheFont();
                    ImGui.EndChild();
                }
                
                // Resizable splitter
                ImGui.SameLine();
                ImGui.Button("##splitter", new float2(8f, -1));
                if (ImGui.IsItemActive())
                {
                    mainContentWidth += ImGui.GetIO().MouseDelta.X;
                    // Clamp to reasonable values
                    if (mainContentWidth < 200f) mainContentWidth = 200f;
                    if (mainContentWidth > windowSize.X - 250f) mainContentWidth = windowSize.X - 250f;
                }
                if (ImGui.IsItemHovered())
                {
                    ImGui.SetMouseCursor(ImGuiMouseCursor.ResizeEW);
                }
                
                // Side pane - calculate remaining width
                ImGui.SameLine();
                float sidePaneWidth = windowSize.X - mainContentWidth - 16f; // Account for splitter and spacing
                ImGui.BeginChild("SidePane", new float2(sidePaneWidth, 0));

                if (showWindow == "vessels")
                {
                    if (selectedVessel != null && selectedVesselObject != null)
                    {
                        ImGui.Text(selectedVessel);
                        DrawBoldSeparator(2.0f, new Vector4(1.0f, 1.0f, 1.0f, 1.0f));
                        ImGui.NewLine();
                        ImGui.Text(selectedVessel);
                        ImGui.Separator();
                        ImGui.Text("Parent:"); ImGui.SameLine();
                        ImGui.Text(selectedVesselObject.Parent.Id.ToString());

                        // ImGui.Text("Orbit Parent:"); ImGui.SameLine();
                        // ImGui.Text(selectedVesselObject.Orbit.Parent.Id.ToString());

                        ImGui.Text("Parts:"); ImGui.SameLine();
                        ImGui.Text(selectedVesselObject.Parts.Count.ToString());

                        ImGui.Text("Total Mass:"); ImGui.SameLine();
                        ImGui.Text(selectedVesselObject.TotalMass.ToString() + " kg /" + (selectedVesselObject.TotalMass / 1000f).ToString() + "t");
                        ImGui.Text("Propellant Mass:"); ImGui.SameLine();
                        ImGui.Text(selectedVesselObject.PropellantMass.ToString() + " kg /" + (selectedVesselObject.PropellantMass / 1000f).ToString() + "t");

                        
                        // Crew
                        if (selectedVesselObject.Crew.Length > 0)
                        {
                            ImGui.Separator();
                            ReadOnlySpan<IVASeat> crew = selectedVesselObject.Crew;
                            ImGui.Text("Crew:");
                            for (int i = 0; i < crew.Length; i++)
                            {
                                KeyHash crewHash = crew[i].AssignedKittenHash;
                                string? crewName = Universe.KittenRoster.Find(crewHash)?.Name;
                                ImGui.Text("   " + crewName);
                            }
                        }
                        // makes a list of nearby vehicles
                        Span<Vehicle> nearbyVehicles = selectedVesselObject.NearbyVehicles;
                        if (nearbyVehicles.Length > 0)
                        {
                            ImGui.Separator();
                            ImGui.Text("Nearby Vehicles:");
                        for (int i = 0; i < nearbyVehicles.Length; i++)
                        {
                            ImGui.Text("   " + nearbyVehicles[i].Id.ToString());
                        }
                        }

                        ImGui.NewLine();
                        // Makes a button to select this vessel as target

                        // If there is no current target set as this vessel, set it as the target.
                        if (Program.ControlledVehicle != null && Program.ControlledVehicle.Target?.Id != selectedVesselObject.Id)
                        {
                                if (ImGui.Button("Set as Target"))
                            {
                                if (Program.ControlledVehicle != null)
                                {
                                    Universe.SetTargetCommand(Program.ControlledVehicle.Id.ToString(), selectedVesselObject.Id.ToString());
                                }
                            }
                        }

                        // If this vessel is already the current target, show a button to unset it as the target.
                        else if (Program.ControlledVehicle != null && Program.ControlledVehicle.Target?.Id == selectedVesselObject.Id)
                        {
                            if (ImGui.Button("Unset Target"))
                            {
                                Universe.UnsetTargetCommand(Program.ControlledVehicle.Id.ToString());
                            }
                        }
                        ImGui.SameLine();
                        // Button to focus AND control this vessel
                        if (ImGui.Button("Focus and Control"))
                        {
                            KSA.Universe.MoveCameraTo(selectedVesselObject);
                            Program.ControlledVehicle = selectedVesselObject;
                        }
                        ImGui.NewLine();

                        // Button to move camera to this vessel
                        if (ImGui.Button("Focus Camera"))
                        {
                            KSA.Universe.MoveCameraTo(selectedVesselObject);
                        }
                        ImGui.SameLine();
                        // Button to control this vessel
                        if (ImGui.Button("Control Vessel"))
                        {
                            Program.ControlledVehicle = selectedVesselObject;
                        }

                        CollectCelestialEncounters(selectedVesselObject, selectedVesselEncounters);

                        DrawCelestialEncounters(selectedVesselObject);




                    }
                    else if (selectedVessel != null)
                    {
                        ImGui.Text("Selected vessel is not available in the current game.");
                    }
                    ImGui.EndChild(); // End side pane
                    ConsoleStyle.PopWidgetStyle();
                    consoleStylePushed = false;
                    ImGui.End();
                    return;
                }

                // First check if the category selected is 'Terms' and make the terms information display
                if (showWindow == "Terms")
                {
                    selectedCategoryIndex = -2;
                    PrintTermsCategory();
                    ImGui.EndChild(); // End side pane
                    ConsoleStyle.PopWidgetStyle();
                    consoleStylePushed = false;
                    ImGui.End();
                    return;
                }

                // If no category is selected yet, show a placeholder message
                if (showWindow == "None")
                {
                    PushTheFont(2f);
                    ImGui.Text("Compendium");
                    DrawBoldSeparator(2.0f, new Vector4(1.0f, 1.0f, 1.0f, 1.0f)); // White color
                    PopTheFont();
                    PushTheFont(1.4f);
                    ImGui.Text(" ");
                    // On the far left hand side of the pane, put text "Toggle all Orbit Lines" and then buttons for "On" and "Off" to toggle all orbit lines in the universe on or off, for users who want to see the full orbital paths of everything in the universe at once without having to click each celestial object and toggle their orbit lines individually.
                    ImGui.Text("         All Orbit Lines");
                    ImGui.SameLine();
                    // The orbit line toggling cycles through all celestials and sets their Compendium orbit visibility mode.
                    ImString allAlwaysText = new ImString("< Always >");
                    if (ImGui.Button(allAlwaysText))
                    {
                        ToggleAllOrbitLines(OrbitVisibilityMode.Always);
                    }
                    ImGui.SameLine();
                    ImString allOnText = new ImString("< On >");
                    if (ImGui.Button(allOnText))
                    {
                        ToggleAllOrbitLines(OrbitVisibilityMode.On);
                    }
                    ImGui.SameLine();
                    ImString allOffText = new ImString("< Off >");
                    if (ImGui.Button(allOffText))
                    {
                        ToggleAllOrbitLines(OrbitVisibilityMode.Off);
                    }


                    ImGui.Text("\n\n\nAstronomicals Information\n\nPlease select a category, astronomical, or option!\n");

                    PopTheFont();
                    //ImTextureDataPtr photoPath = Path.Combine(parentDir ?? "", "Photos", "KSA_Logo.png");
                    //Brutal.ImGuiApi.ImTextureRef myTextureRef = (Path.Combine(parentDir ?? "", "Photos", "KSA_Logo.png"));
                    //ImGui.ImageWithBg(myTextureRef, new float2(sidePaneWidth - 20f, (sidePaneWidth - 20f) * 0.6f));
                    // Puts up a logo image if it exists in the Photos folder - if we can figure out how to do that



                    // var texture = new TextureAsset(
                    // "Content/Compendium/Photos/lol.jpg",
                    // new(new StbTexture.LoadSettings { ForceChannels = 4 }));
                    // var renderer = KSA.Program.GetRenderer();
                    // SimpleVkTexture vkTex;
                    // using (var stagingPool = renderer.Device.CreateStagingPool(renderer.Graphics, 1))
                    // {
                    // vkTex = new SimpleVkTexture(renderer.Device, stagingPool, texture);
                    // }
                    // var sampler = renderer.Device.CreateSampler(Presets.Sampler.SamplerPointClamped, null);
                    // texID = ImGuiBackend.Vulkan.AddTexture(sampler, vkTex.ImageView);

                    // Gets the current pane height and sets the image size to fit within the side pane while maintaining aspect ratio

                    // Checks if the image texture was loaded successfully
                

                    float paneHeight = ImGui.GetContentRegionAvail().Y;
                    float imageSize = Math.Min(sidePaneWidth - 20f, paneHeight);

                    ImGui.Image(texID, new(imageSize, imageSize), new(0f, 0f), new(1f, 1f));



                    ImGui.EndChild(); // End side pane
                    ConsoleStyle.PopWidgetStyle();
                    consoleStylePushed = false;
                    ImGui.End();
                    return;
                }

                // Next if regular bodies if selected, then later in 'else' meaning the category was just selected, make special text for the category and it's information / data.
                if (showWindow == "Celestial" && FindSystemStar(selectedCelestialId) is Astronomical selectedStar)
                {
                    DrawStarInformation(selectedStar);
                }
                else if (showWindow == "Celestial")
                {
                    ImGui.Separator();
                    // pushes a larger font only for the selected celestial id display
                    PushTheFont(1.7f);
                    ImString selectedIdText = new ImString($"{GetBodyDisplayName(selectedCelestialId)}");
                    ImGui.Text(selectedIdText);
                    PopTheFont();
                    PushTheFont(1);
                    ImGui.Text(" ");
                    
                    // Find the selected celestial object in the selected star system's tree
                    
                    if (selectedCelestialId != "None" && GetSelectedRoot() != null)
                    {
                        selectedCelestial = FindCelestialByKey(GetSelectedRoot(), selectedCelestialId);
                    }

                    // Try to get the JSON data for the selected celestial loaded into a bodyJson object.
                    CompendiumData? bodyJson = selectedCelestial is Celestial selectedBody ? GetBodyJsonData(selectedBody) : null;
    
                    // If selectedCelestial was found, display its information, checking at each step if the specific data being looked for is available.
                    if (selectedCelestialId != "None")
                    {
                        if (selectedCelestial != null)
                        {
                        var celestial = selectedCelestial;
                        CopyOnWriteList<IOrbiter>? children = null;
                        if (celestial is IParentBody parentBody && parentBody.Children != null)
                        {
                            children = parentBody.Children;
                        }

                        // Show URL link if JSON data with URL is available
                        if (bodyJson != null && !string.IsNullOrEmpty(bodyJson.WikipediaUrl))
                        { 
                            ImString linkText = new ImString($"https://en.wikipedia.org/wiki/{bodyJson.WikipediaUrl}");
                            ImString labelText = new ImString($"Wikipedia Page: {bodyJson.WikipediaUrl}");
                            ImGui.TextLinkOpenURL(labelText, linkText);
                        }
                        DrawBoldSeparator(2.0f, new Vector4(1.0f, 1.0f, 1.0f, 1.0f)); // White color
                        ImGui.Text(" ");
                        // Mean Radius
                        if (bodyJson != null && !float.IsNaN(bodyJson.RadiusKm))
                        { ImString radiusText = new ImString($"Mean Radius: {bodyJson.RadiusKm} km");
                          ImGui.Text(radiusText); }
                        else { ImGui.Text("Mean Radius: N/A"); }
                        // Mass
                        if (bodyJson != null && !string.IsNullOrEmpty(bodyJson.MassText))
                        { ImGui.Text(bodyJson.MassText); }
                        else
                        { ImGui.Text("Mass: N/A"); }
                        // Surface Gravity
                        if (bodyJson != null && !string.IsNullOrEmpty(bodyJson.GravityText))
                        { ImGui.Text(bodyJson.GravityText); }
                        else
                        { ImGui.Text("Gravity (Surface): N/A"); }
                        // Escape Velocity
                        if (bodyJson != null && !string.IsNullOrEmpty(bodyJson.EscapeVelocityText))
                        { ImGui.Text(bodyJson.EscapeVelocityText); }
                        else
                        { ImGui.Text("Escape Velocity: N/A"); }

                        // This makes the same button that appears if showOrbitalProperties is selected to expand but also displays it here for faster access if it's available.
                        if (bodyJson != null)
                            {
                                if (bodyJson.HasAtmosphere)
                                {
                                    if (!string.IsNullOrEmpty(bodyJson.AtmosphereHeightText))
                                    { ImGui.Text(bodyJson.AtmosphereHeightText); }
                                    else
                                    { ImGui.Text("Has Atmosphere"); }

                                    if (!string.IsNullOrEmpty(bodyJson.SLPressureText))
                                    { ImGui.Text(bodyJson.SLPressureText); }
                                    else
                                    { ImGui.Text("Sea Level Pressure: N/A"); }

                                    ImGui.PushID(new ImString($"DensityGraph_{celestial.Id}"));
                                    // Creates a unique button ID for the atmospheric graphs button to avoid conflicts with other buttons in the UI.  adds a ## to make the button ID unique.
                                    ImString atmoButtonId = new ImString($"ATMOSPHERIC GRAPHS");
                                    if (ConsoleWidgets.Button(atmoButtonId))
                                    {
                                        atmosphereGraphCelestial = celestial as Celestial;
                                        showAtmosphereDensityWindow = atmosphereGraphCelestial != null;
                                        atmosphereGraphSelectedAltitudeKm = 0f;
                                    }
                                    ImGui.PopID();
                                }
                            }

                        ImGui.Text(" ");
                        // Makes a button to toggle showing or hiding a subsection for displaying the orbital properties of the selected celestial object.
                        // Always starts hidden until button is clicked.
                        bool showOrbitalProperties = false;
                        ImString orbitalHeader = new ImString("More Celestial Properties");
                        if (ImGui.CollapsingHeader(orbitalHeader))
                        {
                            showOrbitalProperties = true;
                        }
                        if (showOrbitalProperties)
                        {
                            // Makes a smaller font size for the celestial properties section
                            PushTheFont(1.0f);
                            ImGui.Text(" ");             
                            // Axial Tilt
                            if (bodyJson != null && !string.IsNullOrEmpty(bodyJson.ThisTiltText))
                            { ImGui.Text(bodyJson.ThisTiltText); }
                            else
                            { ImGui.Text("Axial Tilt: N/A"); }
                            // Eccentricity
                            if (bodyJson != null && !string.IsNullOrEmpty(bodyJson.EccentricityText))
                            { ImGui.Text(bodyJson.EccentricityText); }
                            else
                            { ImGui.Text("Eccentricity: N/A"); }
                            // Inclination
                            if (bodyJson != null && !string.IsNullOrEmpty(bodyJson.InclinationText))
                            { ImGui.Text(bodyJson.InclinationText); }
                            else
                            { ImGui.Text("Inclination: N/A"); }
                            // Orbital Period
                            if (bodyJson != null && !string.IsNullOrEmpty(bodyJson.OrbitalPeriod))
                            { ImGui.Text("Orbital period: " + bodyJson.OrbitalPeriod); }
                            else
                            { ImGui.Text("Orbital Period: N/A"); }
                            // Sidereal Period / Tidal Lock
                            if (bodyJson != null)
                            {
                                if (bodyJson.TidalLockText == "False" && !string.IsNullOrEmpty(bodyJson.SiderealPeriodText))
                                { ImGui.Text(bodyJson.SiderealPeriodText); }
                                else if (bodyJson.TidalLockText == "True" || bodyJson.TidalLockText == "Tidally locked rotation")
                                { ImGui.Text(bodyJson.TidalLockText); }
                                else 
                                { ImGui.Text("Sidereal Period: N/A"); }
                            }
                            // Semi-Major Axis / Semi-Minor Axis / Orbit Type
                            if (bodyJson != null)
                            {
                                if (!string.IsNullOrEmpty(bodyJson.SemiMajorAxisText))
                                { ImGui.Text(bodyJson.SemiMajorAxisText); }
                                else
                                { ImGui.Text("Semi-Major Axis: N/A"); }

                                if (!string.IsNullOrEmpty(bodyJson.SemiMinorAxisText))
                                { ImGui.Text(bodyJson.SemiMinorAxisText); }
                                else
                                { ImGui.Text("Semi-Minor Axis: N/A"); }

                                if (!string.IsNullOrEmpty(bodyJson.OrbitTypeText) && bodyJson.OrbitTypeText != "Elliptical")
                                { ImGui.Text(bodyJson.OrbitTypeText); }
                            }

                            // Sphere of Influence
                            if (bodyJson != null && !string.IsNullOrEmpty(bodyJson.SphereOfInfluenceText))
                            { ImGui.Text(bodyJson.SphereOfInfluenceText); }
                            else
                            { ImGui.Text("Sphere of Influence: N/A"); }

                            // current speed
                            // ImGui.Text("Current Speed: " + DistanceReference.FromMeters(celestial.OrbitalSpeed).ToNearestPerSecond());
                            ImGui.Text("Current Speed: " + DistanceReference.FromMeters(celestial.OrbitalSpeed).InKilometers().ToString("N2") + " km/s");

                            ImGui.Separator();
                            // Atmosphere properties
                            if (bodyJson != null)
                            {
                                if (bodyJson.HasAtmosphere)
                                {
                                    if (!string.IsNullOrEmpty(bodyJson.AtmosphereHeightText))
                                    { ImGui.Text(bodyJson.AtmosphereHeightText); }
                                    else
                                    { ImGui.Text("Has Atmosphere"); }

                                    if (!string.IsNullOrEmpty(bodyJson.SLPressureText))
                                    { ImGui.Text(bodyJson.SLPressureText); }
                                    else
                                    { ImGui.Text("Sea Level Pressure: N/A"); }

                                    ImGui.PushID(new ImString($"DensityGraph_{celestial.Id}"));
                                    ImString atmoButtonId = new ImString($"ATMOSPHERIC GRAPHS ");
                                    if (ConsoleWidgets.Button(atmoButtonId))
                                    {
                                        Celestial? atmosphereGraphCelestial = celestial;
                                        showAtmosphereDensityWindow = atmosphereGraphCelestial != null;
                                        atmosphereGraphSelectedAltitudeKm = 0f;
                                    }
                                    ImGui.PopID();
                                }
                                else
                                { ImGui.Text("Atmosphere: None"); }
                            }
  
                            PopTheFont();
                        }
                                            
                        DrawBoldSeparator(2.0f, new Vector4(1.0f, 1.0f, 1.0f, 1.0f)); // White color
                        ImGui.Text(" ");
                        // Makes a button to focus on the selected celestial objeect, but does not put a newline after it
                        ImString focusText = new ImString($"Focus Camera on {GetBodyDisplayName(celestial)}");
                        if (ImGui.Button(focusText))
                        {
                            KSA.Universe.MoveCameraTo(celestial);
                        }
                        ImGui.SameLine(); ImGui.Text(" | "); ImGui.SameLine();
                        ImGui.Text("Orbit Line:");
                        ImGui.SameLine();
                        OrbitVisibilityMode currentOrbitMode = GetOrbitVisibilityMode(celestial);
                        DrawOrbitModeButtons($"orbitMode_{celestial.Id}", currentOrbitMode, mode => SetOrbitVisibilityMode(celestial, mode));
                        ImGui.SameLine();
                        string celestialColorStateKey = $"celestialOrbitColor_{celestial.Id}";
                        bool showCelestialOrbitColor = DrawOrbitColorDropdownButton(celestialColorStateKey, new[] { celestial });
                        ImGui.SameLine();
                        ImGui.Text($"({currentOrbitMode})");

                        if (showCelestialOrbitColor)
                        {
                            DrawOrbitColorDropdownContents(celestialColorStateKey, new[] { celestial });
                        }

                        DrawTargetControls(celestial);

                        // If the selectedcelestial has moons/children, make a button which toggles all of their orbit lines on/off
                        if (children != null && children.Count > 0)
                        {
                            ImGui.Text(" ");
                            ImString toggleMoonsText = new ImString("Toggle All Satellite Body Orbits:  ");
                            ImGui.Text(toggleMoonsText); ImGui.SameLine();
                            ImString moonsAlwaysText = new ImString("< Always >");
                            if (ImGui.Button(moonsAlwaysText))
                            {
                                foreach (var child in children)
                                {
                                    if (child is Celestial cel)
                                    {
                                        SetOrbitVisibilityMode(cel, OrbitVisibilityMode.Always);
                                    }
                                }
                            }
                            ImGui.SameLine();
                            ImString moonsOnText = new ImString("< On >");
                            if (ImGui.Button(moonsOnText))
                            {
                                foreach (var child in children)
                                {
                                    if (child is Celestial cel)
                                    {
                                        SetOrbitVisibilityMode(cel, OrbitVisibilityMode.On);
                                    }
                                }
                            }
                            ImGui.SameLine();
                            ImString moonsOffText = new ImString("< Off >");
                            if (ImGui.Button(moonsOffText))
                            {
                                foreach (var child in children)
                                {
                                    if (child is Celestial cel)
                                    {
                                        SetOrbitVisibilityMode(cel, OrbitVisibilityMode.Off);
                                    }
                                }
                            }
                        }
                        // Now checks to see if the body is a Parent and has more than one group of Child OrbitLineGroups.  If so, make buttons to toggle each group on/off
                        var orbitLineGroups = new HashSet<string>();
                        if (children != null)
                        {
                        foreach (var child in children)
                        {
                            if (child is Celestial cel)
                            {
                                // Try to get the OrbitLineGroup from the JSON data for this child celestial
                                CompendiumData? childBodyJson = GetBodyJsonData(cel);
                                if (childBodyJson != null && !string.IsNullOrEmpty(childBodyJson.OrbitLineGroup))
                                    { orbitLineGroups.Add(childBodyJson.OrbitLineGroup); }
                            }
                        }
                        }
                        if (orbitLineGroups.Count > 1)
                        {
                            ImGui.Text(" ");
                            ImString orbitGroupText = new ImString("Orbit Lines by Group:  ");
                            ImGui.Text(orbitGroupText);
                            ImGui.Separator();
                            foreach (var group in orbitLineGroups)
                            {
                                ImGui.BulletText($" "); ImGui.SameLine();
                                ImString groupAlwaysText = new ImString($"< Always >##groupAlways_{group}");
                                if (ImGui.Button(groupAlwaysText))
                                {
                                    if (children != null)
                                    foreach (var child in children)
                                    {
                                        if (child is Celestial cel)
                                        {
                                            CompendiumData? childBodyJson = GetBodyJsonData(cel);
                                            if (childBodyJson != null && childBodyJson.OrbitLineGroup == group)
                                                { SetOrbitVisibilityMode(cel, OrbitVisibilityMode.Always); }
                                        }
                                    }
                                }
                                ImGui.SameLine();
                                ImString groupOnText = new ImString($"< On >##groupOn_{group}");
            
                                if (ImGui.Button(groupOnText))
                                {
                                    if (children != null)
                                    foreach (var child in children)
                                    {
                                        if (child is Celestial cel)
                                        {
                                            CompendiumData? childBodyJson = GetBodyJsonData(cel);
                                            if (childBodyJson != null && childBodyJson.OrbitLineGroup == group)
                                                { SetOrbitVisibilityMode(cel, OrbitVisibilityMode.On); }
                                        }
                                    }
                                }
                                ImGui.SameLine();
                                ImString groupOffText = new ImString($"< Off >##groupOff_{group}");
                                if (ImGui.Button(groupOffText))
                                {
                                    if (children != null)
                                    foreach (var child in children)
                                    {
                                        if (child is Celestial cel)
                                        {
                                            CompendiumData? childBodyJson = GetBodyJsonData(cel);
                                            if (childBodyJson != null && childBodyJson.OrbitLineGroup == group)
                                                { SetOrbitVisibilityMode(cel, OrbitVisibilityMode.Off); }
                                        }
                                    }
                                }
                                ImGui.SameLine();
                                string childGroupColorStateKey = $"childGroupColor_{selectedCelestialId}_{group}";
                                var childGroupCelestials = GetOrbitGroupCelestials(selectedCategoryKey, group, selectedCelestialId);
                                bool showChildGroupColor = DrawOrbitColorDropdownButton(childGroupColorStateKey, childGroupCelestials);

                                ImGui.SameLine();
                                ImString groupText = new ImString($"{group}");
                                ImGui.Text(groupText);

                                if (showChildGroupColor)
                                {
                                    DrawOrbitColorDropdownContents(childGroupColorStateKey, childGroupCelestials);
                                }
                            }
                        }
                        ImGui.Text(" ");

                        // After displaying the celestial properties, show JSON compendium data if available
                        if (bodyJson != null)
                        {
                            DrawBodyJsonText(bodyJson);
                        }
                        }
                    }
                    else
                        { ImGui.Text("\nSelect a category and celestial body!"); }
                    
                    PopTheFont();
                }
                if (showWindow == "Category" && selectedCategoryKey == StarsCategoryKey)
                {
                    DrawStarsCategoryInformation();
                }
                else if (showWindow == "Category")
                {
                    // This means category was selected but a body was not selected yet
                    // This is effectively the "category option / information" screen.

                    // Pushes font for category-level data display
                    PushTheFont(1.9f);
                    ImString categoryTitle = new ImString($"{selectedCategoryKey}");
                    ImGui.Text(categoryTitle);
                    PopTheFont();
                    DrawBoldSeparator(2.0f, new Vector4(1.0f, 1.0f, 1.0f, 1.0f)); // White color

                    // Now makes Buttons that can < on > and < off > all orbit lines for all bodies in this category
                    
                    PushTheFont(1.2f);
                    ImGui.Text(" ");
                    ImString toggleCategoryOrbitsText = new ImString($"Toggle ALL Orbit Lines for {selectedCategoryKey}");
                    ImGui.Text(toggleCategoryOrbitsText); ImGui.Text(" ");
                    
                    // Makes three buttons to force Always, use default On behavior, or turn orbit lines Off for the whole category.
                    ImString categoryAlwaysText = new ImString("< Always >");
                    if (ImGui.Button(categoryAlwaysText))
                    { ToggleCategoryOrbits(selectedCategoryKey, OrbitVisibilityMode.Always); }
                    ImGui.SameLine();

                    ImString categoryOnText = new ImString("< On >");
                    if (ImGui.Button(categoryOnText))
                    { ToggleCategoryOrbits(selectedCategoryKey, OrbitVisibilityMode.On); }
                    ImGui.SameLine();

                    ImString categoryOffText = new ImString("< Off >");
                    if (ImGui.Button(categoryOffText))
                    { ToggleCategoryOrbits(selectedCategoryKey, OrbitVisibilityMode.Off); }
                    ImGui.SameLine();

                    string categoryColorStateKey = $"categoryColor_{selectedCategoryKey}";
                    var categoryCelestials = GetCategoryCelestials(selectedCategoryKey);
                    bool showCategoryColor = DrawOrbitColorDropdownButton(categoryColorStateKey, categoryCelestials);
                    ImGui.Text(" ");

                    if (!string.Equals(selectedCategoryKey, "Planets", StringComparison.OrdinalIgnoreCase))
                    {
                        var subgroupKeys = GetCategorySubgroupKeys(selectedCategoryKey);
                        if (subgroupKeys.Count > 0)
                        {
                            ImGui.Separator();
                            ImGui.Text("Subcategory Orbit Lines:");
                            ImGui.Text(" ");

                            foreach (var subgroupKey in subgroupKeys)
                            {
                                ImGui.BulletText(" "); ImGui.SameLine();

                                ImString subgroupAlwaysText = new ImString($"< Always >##categoryGroupAlways_{subgroupKey}");
                                if (ImGui.Button(subgroupAlwaysText))
                                {
                                    ToggleOrbitGroupOrbits(selectedCategoryKey, subgroupKey, OrbitVisibilityMode.Always);
                                }
                                ImGui.SameLine();

                                ImString subgroupOnText = new ImString($"< On >##categoryGroupOn_{subgroupKey}");
                                if (ImGui.Button(subgroupOnText))
                                {
                                    ToggleOrbitGroupOrbits(selectedCategoryKey, subgroupKey, OrbitVisibilityMode.On);
                                }
                                ImGui.SameLine();

                                ImString subgroupOffText = new ImString($"< Off >##categoryGroupOff_{subgroupKey}");
                                if (ImGui.Button(subgroupOffText))
                                {
                                    ToggleOrbitGroupOrbits(selectedCategoryKey, subgroupKey, OrbitVisibilityMode.Off);
                                }
                                ImGui.SameLine();

                                string categoryGroupColorStateKey = $"categoryGroupColor_{selectedCategoryKey}_{subgroupKey}";
                                var subgroupCelestials = GetOrbitGroupCelestials(selectedCategoryKey, subgroupKey);
                                bool showCategoryGroupColor = DrawOrbitColorDropdownButton(categoryGroupColorStateKey, subgroupCelestials);
                                ImGui.SameLine();

                                bool isSelectedGroup =
                                    showWindow == "Group" &&
                                    string.Equals(selectedOrbitGroupKey, subgroupKey, StringComparison.OrdinalIgnoreCase) &&
                                    string.IsNullOrWhiteSpace(selectedOrbitGroupParentBodyKey);

                                if (isSelectedGroup)
                                {
                                    PushTheColor("ltblue");
                                }

                                ImString subgroupButtonText = new ImString($"({subgroupKey})##categoryGroup_{subgroupKey}");
                                if (ImGui.Selectable(subgroupButtonText, isSelectedGroup))
                                {
                                    selectedCelestial = null;
                                    selectedCelestialId = "Group";
                                    selectedOrbitGroupKey = subgroupKey;
                                    selectedOrbitGroupParentBodyKey = null;
                                    showWindow = "Group";
                                }

                                if (isSelectedGroup)
                                {
                                    ImGui.PopStyleColor(1);
                                }

                                if (showCategoryGroupColor)
                                {
                                    DrawOrbitColorDropdownContents(categoryGroupColorStateKey, subgroupCelestials);
                                }
                            }

                            ImGui.Text(" ");
                        }
                    }

                    if (showCategoryColor)
                    {
                        DrawOrbitColorDropdownContents(categoryColorStateKey, categoryCelestials);
                    }
                    PopTheFont();

                    // Add this at class level (private static):
                    // private static Dictionary<string, (float r, float g, float b)>? categoryOrbitColorDict;
                    // Category was just selected - show category-level data if available
                    CompendiumData? categoryData = null;
                    TryGetListGroupData(selectedCategoryKey, out categoryData);

                    // If category data was found, display its text and Wikipedia URL if available
                    if (categoryData != null)
                    {
                        PushTheFont(1.2f);
                        DrawBoldSeparator(2.0f, new Vector4(1.0f, 1.0f, 1.0f, 1.0f)); // White color
                        ImGui.Text(" ");
                        if (categoryData.CatText != null)
                        {
                            ImGui.TextWrapped(categoryData.CatText);
                        }
                        // Only show Wikipedia URL if CatText is also present
                        if (categoryData.CatText != null)
                        {
                            ImGui.Text(" ");
                            if (categoryData.CatWikipediaUrl != null)
                            {
                                ImGui.Text("Wikipedia Url:");
                                ImString linkText = new ImString($"https://en.wikipedia.org/wiki/{categoryData.CatWikipediaUrl}");
                                ImGui.TextLinkOpenURL(linkText);
                                ImGui.Text(" ");
                            }
                        }
                        PopTheFont();
                    }
                }
                if (showWindow == "Group" && !string.IsNullOrWhiteSpace(selectedOrbitGroupKey))
                {
                    PushTheFont(1.9f);
                    ImString groupTitle = new ImString($"{selectedOrbitGroupKey}");
                    ImGui.Text(groupTitle);
                    PopTheFont();

                    if (!string.IsNullOrWhiteSpace(selectedOrbitGroupParentBodyKey))
                    {
                        ImGui.Text(new ImString($"Subgroup of {GetBodyDisplayName(selectedOrbitGroupParentBodyKey)}"));
                    }
                    else
                    {
                        ImGui.Text(new ImString($"Subgroup in {selectedCategoryKey}"));
                    }

                    DrawBoldSeparator(2.0f, new Vector4(1.0f, 1.0f, 1.0f, 1.0f)); // White color

                    PushTheFont(1.2f);
                    ImGui.Text(" ");
                    ImString toggleGroupOrbitsText = new ImString($"Toggle Orbit Lines for {selectedOrbitGroupKey}");
                    ImGui.Text(toggleGroupOrbitsText);
                    ImGui.Text(" ");

                    ImString groupAlwaysText = new ImString("< Always >##selectedGroupAlways");
                    if (ImGui.Button(groupAlwaysText))
                    {
                        ToggleOrbitGroupOrbits(selectedCategoryKey, selectedOrbitGroupKey, OrbitVisibilityMode.Always, selectedOrbitGroupParentBodyKey);
                    }
                    ImGui.SameLine();

                    ImString groupOnText = new ImString("< On >##selectedGroupOn");
                    if (ImGui.Button(groupOnText))
                    {
                        ToggleOrbitGroupOrbits(selectedCategoryKey, selectedOrbitGroupKey, OrbitVisibilityMode.On, selectedOrbitGroupParentBodyKey);
                    }
                    ImGui.SameLine();

                    ImString groupOffText = new ImString("< Off >##selectedGroupOff");
                    if (ImGui.Button(groupOffText))
                    {
                        ToggleOrbitGroupOrbits(selectedCategoryKey, selectedOrbitGroupKey, OrbitVisibilityMode.Off, selectedOrbitGroupParentBodyKey);
                    }
                    ImGui.SameLine();

                    string groupColorStateKey = $"selectedGroupColor_{selectedCategoryKey}_{selectedOrbitGroupParentBodyKey ?? "all"}_{selectedOrbitGroupKey}";
                    var selectedGroupCelestials = GetOrbitGroupCelestials(selectedCategoryKey, selectedOrbitGroupKey, selectedOrbitGroupParentBodyKey);
                    bool showSelectedGroupColor = DrawOrbitColorDropdownButton(groupColorStateKey, selectedGroupCelestials);
                    ImGui.Text(" ");

                    if (showSelectedGroupColor)
                    {
                        DrawOrbitColorDropdownContents(groupColorStateKey, selectedGroupCelestials);
                        ImGui.Text(" ");
                    }
                    PopTheFont();

                    CompendiumData? groupData = null;
                    TryGetListGroupData(selectedOrbitGroupKey, out groupData);

                    PushTheFont(1.2f);
                    DrawBoldSeparator(2.0f, new Vector4(1.0f, 1.0f, 1.0f, 1.0f)); // White color
                    ImGui.Text(" ");

                    if (groupData?.CatText != null)
                    {
                        ImGui.TextWrapped(groupData.CatText);
                    }
                    else
                    {
                        ImGui.TextWrapped("No additional compendium text is currently defined for this subgroup.");
                    }

                    if (groupData?.CatWikipediaUrl != null)
                    {
                        ImGui.Text(" ");
                        ImGui.Text("Wikipedia Url:");
                        ImString linkText = new ImString($"https://en.wikipedia.org/wiki/{groupData.CatWikipediaUrl}");
                        ImGui.TextLinkOpenURL(linkText);
                        ImGui.Text(" ");
                    }

                    PopTheFont();
                }
                ImGui.EndChild(); // End side pane

                ConsoleStyle.PopWidgetStyle();
                consoleStylePushed = false;
                ImGui.End();
            
            }
            catch (Exception ex)
            {
                Console.WriteLine($"Compendium OnAfterUi error: {ex.Message}");
                Console.WriteLine($"Stack trace: {ex.StackTrace}");
                
                // Try to clean up ImGui state on exception

                if (consoleStylePushed)
                {
                    try { ConsoleStyle.PopWidgetStyle(); } catch { }
                }
                try { ImGui.EndChild(); } catch { }
                try { ImGui.End(); } catch { }
            }

        }

        private static void DrawAtmosphereDensityGraphPopup()
        {
            // Uncomment to set the atmosphere graph celestial to the currently selected celestial and make graph celestial object change immediate.
            //atmosphereGraphCelestial = selectedCelestial as Celestial;
            
            if (!showAtmosphereDensityWindow ) return;

            // Doing it this way keeps the window if a newly selected celestial has no atmosphere but changes it if the currently selected celestial is different than the current window atmospheric celestial.
            Celestial? thisCelestial = selectedCelestial as Celestial;
            PhysicalAtmosphere? thisAtmoTest = thisCelestial?.GetPhysicalAtmosphere();

            if (atmosphereGraphCelestial != null && atmosphereGraphCelestial.GetAtmosphereReference() == null) return;
            if (atmosphereGraphCelestial != thisCelestial && thisAtmoTest != null)
                atmosphereGraphCelestial = thisCelestial;


            PhysicalAtmosphere? thisAtmosphere = atmosphereGraphCelestial?.GetPhysicalAtmosphere();
            if (thisAtmosphere == null) return;


            
            ImGui.SetNextWindowSize(atmosphereGraphWindowSize, ImGuiCond.FirstUseEver);
            if (!ImGui.Begin("Atmospheric Properties", ref showAtmosphereDensityWindow, ImGuiWindowFlags.None))
            {
                ImGui.End();
                return;
            }


            var composition = thisAtmosphere.Mixture.Components;
            var thing = thisAtmosphere.Mixture;

            if (atmosphereGraphCelestial == null) return;

            // makes the text for this part larger as a header
            PushTheFont(1.3f);
            ImGui.Text($"{GetBodyDisplayName(atmosphereGraphCelestial)} atmospheric composition:");
            PopTheFont(); // Restore the previous font after the header
            ImGui.Separator();
            foreach (var component in composition)
            {
                ImGui.Text($"{component.Gas.Name}: {component.MoleFraction:P2}");
            }

            //example var densityAtSelectedAltitude = atmosphereGraphCelestial.GetPhysicalAtmosphere().ComputeConditionsAtAltitude(0).Density;
            DrawBoldSeparator(2.0f, new Vector4(1.0f, 1.0f, 1.0f, 1.0f)); // White color
            ImGui.NewLine();

            // Re-writes the above commented out atmosphere graph using the fixed new atmosphere classes and methods, after big changes to how atmospheres work in the system.
            float cutoffMeters = (float)thisAtmosphere.Height;
            float cutoffKilometersValue = (float)(cutoffMeters / 1000.0);
            const int sampleCount = 250;
            var densities = new float[sampleCount];
            var pressures = new float[sampleCount];
            var temperatures = new float[sampleCount];
            float maximumDensity = 0f;
            float maximumPressure = 0f;
            float maximumTemperature = 0f;

            for (int index = 0; index < sampleCount; index++)
            {
                float altitudeMeters = cutoffMeters * index / (sampleCount - 1);

                var density = thisAtmosphere.ComputeDensityAtAltitude(altitudeMeters);
                var pressure = thisAtmosphere.ComputePressureAtAltitude(altitudeMeters);
                var temperature = thisAtmosphere.ComputeTemperatureAtAltitude(altitudeMeters);


                densities[index] = (float)density;
                pressures[index] = (float)pressure;
                temperatures[index] = (float)temperature;
                if (densities[index] > maximumDensity) maximumDensity = densities[index];
                if (pressures[index] > maximumPressure) maximumPressure = pressures[index];
                
                if (temperatures[index] > maximumTemperature) maximumTemperature = temperatures[index];

            }

            // the result of this maximumTemperature is unit type of Kelvin
            float selectedTemperature = (float)thisAtmosphere.ComputeTemperatureAtAltitude(atmosphereGraphSelectedAltitudeKm * 1000.0);
            // the result of this maximumPressure is unit type of Pascals
            float selectedPressure = (float)thisAtmosphere.ComputePressureAtAltitude(atmosphereGraphSelectedAltitudeKm * 1000.0);
            // the result of this selectedDensity is unit type of kg/m^3
            float selectedDensity = (float)thisAtmosphere.ComputeDensityAtAltitude(atmosphereGraphSelectedAltitudeKm * 1000.0);

            // now makes a percent relative to the maximum values for each for display later
            float selectedDensityPercent = selectedDensity / maximumDensity * 100f;
            float selectedPressurePercent = selectedPressure / maximumPressure * 100f;
            float selectedTemperaturePercent = selectedTemperature / maximumTemperature * 100f;

            ImGui.Text($"{GetBodyDisplayName(atmosphereGraphCelestial)} atmospheric profile:");
            ImGui.Separator();
            ImGui.Text($"Height (km): {cutoffKilometersValue}");
            ImGui.Text($"Density (kg/m^3)(max): {maximumDensity:N4}");
            ImGui.Separator();
            ImGui.NewLine();
            ImGui.Text("Set an altitude (km) with the slider bar or entry box");
            ImGui.SliderFloat("Altitude (km)", ref atmosphereGraphSelectedAltitudeKm, 0f, cutoffKilometersValue);
            // A text entry box that you can also use to set the same selected altitude
            ImGui.InputFloat("##SelectedAltitude", ref atmosphereGraphSelectedAltitudeKm, 0.1f, 1f);
            if (atmosphereGraphSelectedAltitudeKm < 0f) atmosphereGraphSelectedAltitudeKm = 0f;
            if (atmosphereGraphSelectedAltitudeKm > cutoffKilometersValue) atmosphereGraphSelectedAltitudeKm = cutoffKilometersValue;
            
            // Before the following charts of density, pressure, and temperature - put a horizontal row of 3 buttons, each if enabled shows it's chart, and if not enabled does not make that chart

            DrawToggleButton("Density", showDensityChart, () => showDensityChart = !showDensityChart) ;
            ImGui.SameLine();
            DrawToggleButton("Pressure", showPressureChart, () => showPressureChart = !showPressureChart) ;
            ImGui.SameLine();
            DrawToggleButton("Temperature", showTemperatureChart, () => showTemperatureChart = !showTemperatureChart) ;

            // if the chart is not enabled just do nothing silently but if enabled do all of this
            if (showDensityChart)
            {
                ImGui.Text($"Selected: {atmosphereGraphSelectedAltitudeKm:N3} km -->  Density: {selectedDensity:N6} kg/m^3 / {selectedDensityPercent:N2}% max");
                ImGui.Separator();
                float minDensity = densities.Min();
                DrawAtmosphereChart("AtmosphereDensityCanvas", densities, (float)cutoffKilometersValue, maximumDensity, atmosphereGraphSelectedAltitudeKm, selectedDensity, "Density (kg/m³)", new ImColor8(102, 180, 255, 255), minDensity);
            }
            if (showPressureChart)
            {
                ImGui.Text("Pressure units:");
                ImGui.SameLine();

                // First makes a combo box to select the pressure unit type, gets from this both a name and the index of the selected unit for later conversion - which uses the same index as ConvertPressureFromPascals
                string[] pressureUnits = { "Pascal", "kPa", "atm", "bar", "psi", "mmHg" };
                ImGui.Combo("##PressureUnits", ref atmosphereGraphPressureUnitIndex, pressureUnits, pressureUnits.Length);

                // Next make a conversion of the pressures array and selected pressure to the selected unit type for use with the chart
                pressures = pressures.Select(p => ConvertPressureFromPascals(p, atmosphereGraphPressureUnitIndex)).ToArray();
                selectedPressure = ConvertPressureFromPascals(selectedPressure, atmosphereGraphPressureUnitIndex);
                maximumPressure = ConvertPressureFromPascals(maximumPressure, atmosphereGraphPressureUnitIndex);
                float minPressure = pressures.Min();

                ImGui.Text($"Selected pressure: {selectedPressure:N6} {pressureUnits[atmosphereGraphPressureUnitIndex]} / {selectedPressurePercent:N2}% max");

                DrawAtmosphereChart("AtmospherePressureCanvas", pressures, cutoffKilometersValue, maximumPressure, atmosphereGraphSelectedAltitudeKm, selectedPressure, $"Pressure ({pressureUnits[atmosphereGraphPressureUnitIndex]})", new ImColor8(255, 202, 92, 255), minPressure);
            }


            if (showTemperatureChart)
            {
                // TEMPERATURE

                string[] temperatureUnits = { "Kelvin", "Celsius", "Fahrenheit" };
                ImGui.Text("Temperature units:");
                ImGui.SameLine();
                ImGui.Combo("##TemperatureUnits", ref atmosphereGraphTemperatureUnitIndex, temperatureUnits, temperatureUnits.Length);

                selectedTemperature = ConvertTemperatureFromKelvin(selectedTemperature, atmosphereGraphTemperatureUnitIndex);
                ImGui.Text($"Selected temperature: {selectedTemperature:N2} {temperatureUnits[atmosphereGraphTemperatureUnitIndex]}");

                temperatures = temperatures.Select(t => ConvertTemperatureFromKelvin(t, atmosphereGraphTemperatureUnitIndex)).ToArray();
                // Need to find max and min temps this way because it can be non linear with altitude - it's not always starting at a max or ending with a min.
                float minTemperature = temperatures.Min();
                float maxTemperature = temperatures.Max();


                ImGui.Text($"Maximum temperature: {maxTemperature:N2} {temperatureUnits[atmosphereGraphTemperatureUnitIndex]}");
                // makes a chart of the atmosphere temperature profile
                DrawAtmosphereChart("AtmosphereTemperatureCanvas", temperatures, cutoffKilometersValue, maxTemperature, atmosphereGraphSelectedAltitudeKm, selectedTemperature, $"Temperature ({temperatureUnits[atmosphereGraphTemperatureUnitIndex]})", new ImColor8(255, 92, 92, 255), minTemperature);
            }



            ImGui.End();
        }
        private static float ConvertTemperatureFromKelvin(float kelvin, int unitIndex)
        {
            return unitIndex switch
            {
                0 => kelvin,
                // kelvin to celcius
                1 => kelvin - 273.15f,
                // kelvin to fahrenheit
                2 => ((kelvin - 273.15f) * (9f / 5f)) + 32f,
                _ => kelvin
            };
        }
        private static float ConvertPressureFromPascals(float pascals, int unitIndex)
        {
            // Results are returned in the unit specified by unitIndex. 0: Pascal, 1: kPa, 2: atm, 3: bar, 4: psi, 5: mmHg
            return unitIndex switch
            {
                0 => pascals,
                1 => pascals / 1_000f,
                2 => pascals / 101_325f,
                3 => pascals / 100_000f,
                4 => pascals / 6_894.757f,
                5 => pascals / 133.322387f,
                _ => pascals
            };
        }

        private static void DrawAtmosphereChart(string canvasId, float[] values, float cutoffKilometers, float maximumValue, float selectedAltitudeKilometers, float selectedValue, string verticalAxisTitle, ImColor8 curveColor, float minimumValue)
        {
            // new to change is adding a minValue parameter to the chart
            float2 canvasPosition = ImGui.GetCursorScreenPos();
            float2 canvasSize = new float2(ImGui.GetContentRegionAvail().X, 270f);
            const float leftMargin = 110f;
            const float topMargin = 20f;
            const float rightMargin = 20f;
            const float bottomMargin = 55f;
            float2 plotTopLeft = new float2(canvasPosition.X + leftMargin, canvasPosition.Y + topMargin);
            float2 plotBottomRight = new float2(canvasPosition.X + canvasSize.X - rightMargin, canvasPosition.Y + canvasSize.Y - bottomMargin);
            float plotWidth = plotBottomRight.X - plotTopLeft.X;
            float plotHeight = plotBottomRight.Y - plotTopLeft.Y;
            // the value range has to be calculated based on the minimum and maximum values regardless of whether the minimum is zero or not
            float valueRange = maximumValue - minimumValue > 0f ? maximumValue - minimumValue : 1f;

            ImGui.InvisibleButton(canvasId, canvasSize, ImGuiButtonFlags.None);
            var drawList = ImGui.GetWindowDrawList();
            var panelColor = new ImColor8(18, 28, 36, 255);
            var gridColor = new ImColor8(57, 78, 88, 255);
            var axisColor = new ImColor8(190, 210, 220, 255);
            var labelColor = new ImColor8(210, 220, 226, 255);
            var selectionColor = new ImColor8(255, 202, 92, 255);

            drawList.AddRectFilled(canvasPosition, new float2(canvasPosition.X + canvasSize.X, canvasPosition.Y + canvasSize.Y), panelColor, 0f, ImDrawFlags.None);

            // the y axis for the plot needs to be labeled starting with the minimum value and ending with the maximum value
            const int tickCount = 5;
            for (int tick = 0; tick <= tickCount; tick++)
            {
                float fraction = tick / (float)tickCount;
                float x = plotTopLeft.X + plotWidth * fraction;
                float y = plotBottomRight.Y - plotHeight * fraction;
                drawList.AddLine(new float2(x, plotTopLeft.Y), new float2(x, plotBottomRight.Y), gridColor, 1f);
                drawList.AddLine(new float2(plotTopLeft.X, y), new float2(plotBottomRight.X, y), gridColor, 1f);

                string heightLabel = (cutoffKilometers * fraction).ToString("N1");
                string valueLabel = (minimumValue + valueRange * fraction).ToString("N2");
                drawList.AddText(new float2(x - 12f, plotBottomRight.Y + 10f), labelColor, new ImString(heightLabel));
                ImString valueLabelText = new ImString(valueLabel);
                float valueLabelWidth = ImGui.CalcTextSize(valueLabelText).X;
                drawList.AddText(new float2(plotTopLeft.X - valueLabelWidth - 8f, y - ImGui.GetFontSize() * 0.5f), labelColor, valueLabelText);
            }

            drawList.AddLine(plotTopLeft, new float2(plotTopLeft.X, plotBottomRight.Y), axisColor, 2f);
            drawList.AddLine(new float2(plotTopLeft.X, plotBottomRight.Y), plotBottomRight, axisColor, 2f);
            drawList.AddText(new float2(plotTopLeft.X + plotWidth * 0.5f - 65f, canvasPosition.Y + canvasSize.Y - 24f), labelColor, new ImString("Height above surface (km)"));
            ImString axisTitle = new ImString(verticalAxisTitle);
            float axisTitleWidth = ImGui.CalcTextSize(axisTitle).X;
            drawList.AddText(new float2(plotTopLeft.X + (plotWidth - axisTitleWidth) * 0.5f, canvasPosition.Y + 2f), labelColor, axisTitle);

            for (int index = 1; index < values.Length; index++)
            {
                float previousValue = Math.Clamp(values[index - 1] - minimumValue, 0f, valueRange);
                float value = Math.Clamp(values[index] - minimumValue, 0f, valueRange);
                float previousX = plotTopLeft.X + plotWidth * (index - 1) / (values.Length - 1);
                float x = plotTopLeft.X + plotWidth * index / (values.Length - 1);
                float previousY = plotBottomRight.Y - plotHeight * previousValue / valueRange;
                float y = plotBottomRight.Y - plotHeight * value / valueRange;
                drawList.AddLine(new float2(previousX, previousY), new float2(x, y), curveColor, 2f);
            }

            float selectedX = plotTopLeft.X + plotWidth * selectedAltitudeKilometers / cutoffKilometers;
            float selectedY = plotBottomRight.Y - plotHeight * Math.Clamp(selectedValue, 0f, valueRange) / valueRange;
            drawList.AddLine(new float2(selectedX, plotTopLeft.Y), new float2(selectedX, plotBottomRight.Y), selectionColor, 1.5f);
            drawList.AddLine(new float2(selectedX - 5f, selectedY), new float2(selectedX + 5f, selectedY), selectionColor, 2f);
            drawList.AddLine(new float2(selectedX, selectedY - 5f), new float2(selectedX, selectedY + 5f), selectionColor, 2f);
        }

        [StarMapImmediateLoad]
        public void OnImmediateLoad(Mod mod)
        {
            try
            {
                // Gets the current working directory path (of the DLL)
                dllDir = Path.GetDirectoryName(System.Reflection.Assembly.GetExecutingAssembly().Location);
                LoadSettings();

                // Enable orbit visibility and root navigation targeting patches.
                Patcher.Patch();

                // Loads fonts from the Fonts folder
                LoadFonts(dllDir, fontSizeCurrent);

                if (dllDir != null && Directory.Exists(dllDir))
                {
                    // Load celestial body descriptions from JSON files - pass dllDir since LoadCompendiumJsonData will search subdirectories
                    LoadCompendiumJsonData(dllDir);
                }

                // Loads photos found in the Photos folder
                RegisterPhotos();
            }
            catch (Exception ex)
            {
                Console.WriteLine($"=== Compendium - OnImmediateLoad EXCEPTION ===");
                Console.WriteLine($"Error: {ex.Message}");
                Console.WriteLine($"Stack trace: {ex.StackTrace}");
            }
        }
        
        [StarMapAllModsLoaded]
        public void OnFullyLoaded()
        {
            try
            {
                // Loads body categories from the loaded JSON data - this determines buttons to make.
                CategoryLoader();

                categoryKeys = GetCategoryKeys();

                // Makes a single string containing all of the categories in buttonsCatsTree
                //string allCategories = string.Join(", ", buttonsCatsTree.Keys);
                //Console.WriteLine($"Compendium: All categories loaded: {allCategories}");
            }
            catch (Exception ex)
            {
                Console.WriteLine($"=== Compendium - OnFullyLoaded EXCEPTION ===");
                Console.WriteLine($"Error: {ex.Message}");
                Console.WriteLine($"Stack trace: {ex.StackTrace}");
            }
            //Patcher.Patch();  
        }

        [StarMapUnload]
        public void Unload()
        {
            Console.WriteLine("Compendium - Unload");
            ResetVesselEncounterState();
            Patcher.Unload();
        }
    }
}